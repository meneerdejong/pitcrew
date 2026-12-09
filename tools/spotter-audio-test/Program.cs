using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Services;
using NAudio.Wave;

static RaceSpotter.Call Call(string trigger, RaceSpotter.Kind kind) => new(trigger, null, "test", kind, 0);
static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    Console.WriteLine("OK: " + message);
}

var gate = new SpotterAudioGate();
var still = Call("spot_still_there", RaceSpotter.Kind.Side);
var left = Call("spot_car_left", RaceSpotter.Kind.Side);
var clear = Call("spot_clear_left", RaceSpotter.Kind.Side);
var hazard = Call("spot_accident_ahead", RaceSpotter.Kind.Hazard);
var pit = Call("spot_pit_in", RaceSpotter.Kind.Pit);
var faster = Call("spot_faster_behind", RaceSpotter.Kind.Behind);
var pitExit = Call("spot_pit_out_ahead", RaceSpotter.Kind.Pit);
Check(gate.ShouldSpeak(still, 10), "a reminder can start when the air is clear");
gate.Started(10, 1.0);
Check(!gate.ShouldSpeak(still, 10.2) && !gate.ShouldSpeak(pit, 10.2), "reminders and pit entries never cut a playing clip");
Check(gate.ShouldSpeak(left, 10.2) && gate.ShouldSpeak(clear, 10.2) && gate.ShouldSpeak(hazard, 10.2)
    && gate.ShouldSpeak(faster, 10.2) && gate.ShouldSpeak(pitExit, 10.2), "traffic changes and hazards remain immediate");
Check(gate.ShouldSpeak(pit, 11), "secondary calls can speak when the clip ends");
gate.Started(11, 1); gate.Reset();
Check(gate.ShouldSpeak(pit, 11), "a new session clears the old clip");
// A quiet consonant before and after a louder vowel must survive clip preparation.
var samples = new float[CuePlayer.SampleRate];
samples[3000] = .007f; samples[4000] = .5f; samples[5000] = .007f;
using var wav = new MemoryStream();
using (var writer = new WaveFileWriter(wav, WaveFormat.CreateIeeeFloatWaveFormat(CuePlayer.SampleRate, 1)))
    writer.WriteSamples(samples, 0, samples.Length);
var clip = CuePlayer.Load(wav.ToArray());
Check(clip != null && clip.Samples.Count(s => Math.Abs(s - .007f) < .0001f) == 2,
    "quiet consonants survive clip trimming");
var responses = new ResponseManager();
responses.SetLanguage("en");
foreach (string trigger in new[] { "spot_car_left", "spot_car_right", "spot_still_there", "spot_clear_left", "spot_clear_right" })
{
    var lines = responses.GetAllResponses("Carlo", trigger);
    Check(lines.Count > 0 && lines.All(line => line.EndsWith('.') && !line.Contains('?') && line.Length <= 22), trigger + " is a short statement");
}
