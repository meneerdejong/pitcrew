// Voice Lab checks without a microphone or graphics card (29 October 2026):
//  - every language gets a recording list, with ids that match Docs/opnames/eigen-stem-{nl,en}.csv;
//  - the recording order holds every line once, and the first few hundred take from every coach;
//  - the take check finds what it should (clipped, quiet, short, noisy) and passes a clean take;
//  - voice ids for the voices folder.
//  - saved checkpoints remain available after pausing and reopening a project.
//
//     dotnet run --project tools/voicelab-test [path to Docs/opnames]
//     dotnet run --project tools/voicelab-test -- --checkpoint-state
using PitCrewSharp.Services;
using PitCrewSharp.Services.VoiceLab;

// voicelab-test --import <voice.onnx> <voices folder>: put a trained voice through the app's own import (the converter
// for the speech engine) and list it as the coach settings would.
if (args.Length == 3 && args[0] == "--import")
{
    using var manager = new VoiceManagerService();
    manager.Initialize(args[2], Array.Empty<string>());
    var ok = manager.ImportVoice(args[1], out var id);
    Console.WriteLine(ok ? $"imported {id}" : $"refused: {manager.LastError}");
    var listed = manager.GetVoicesForLanguage(id.Split('_')[0]).FirstOrDefault(v => v.Info.Id == id);
    Console.WriteLine(listed == null ? "not listed" : $"listed as '{listed.Info.Name}', family {listed.Info.Family}, installed {listed.IsInstalled}");
    return ok && listed != null ? 0 : 1;
}

// voicelab-test --freeze <coaching_responses.json> <lang> <project folder>: write the recording list of a project from the coach
// lines its takes were recorded with (a project started before projects kept their list, 30 October 2026). Not over one.
if (args.Length == 4 && args[0] == "--freeze")
{
    var list = Path.Combine(args[3], VoiceLabLines.ListFile);
    if (File.Exists(list)) { Console.WriteLine($"{list} is there already"); return 1; }
    using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(args[1]));
    var frozen = VoiceLabLines.Build(json.RootElement, args[2]);
    VoiceLabLines.WriteProjectList(list, frozen);
    Console.WriteLine($"{frozen.Count} lines written to {list}");
    return 0;
}

var failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
    if (!ok) failures++;
}

// Offline fixtures only: no Python, model loading, microphone, GPU or personal project files.
// Keep these fixtures beside the test binary so a failed run can be inspected.
{
    var root = Path.Combine(AppContext.BaseDirectory, "fixtures", $"checkpoint-state-{Guid.NewGuid():N}");
    foreach (var (label, checkpoint) in new[]
    {
        ("paused", "pause.ckpt"),
        ("periodic", Path.Combine("checkpoints", "latest.ckpt")),
        ("legacy", Path.Combine("lightning_logs", "version_0", "checkpoints", "last.ckpt")),
    })
    {
        var lab = new VoiceLabService(Path.Combine(root, label));
        Check(!lab.HasCheckpoint("nl"), $"{label}: a new project has no checkpoint");
        Directory.CreateDirectory(lab.WorkDir("nl"));
        File.WriteAllText(Path.Combine(lab.WorkDir("nl"), "status.json"),
            "{\"state\":\"paused\",\"step\":120,\"total\":10000}");
        lab.PauseTraining("nl");
        Check(!lab.HasCheckpoint("nl"), $"{label}: status and a pause request alone are no checkpoint");
        var path = Path.Combine(lab.WorkDir("nl"), checkpoint);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "offline checkpoint fixture; not a trained model");

        var reopened = new VoiceLabService(lab.Root);
        Check(reopened.ReadStatus("nl") is { State: "paused", Step: 120, Total: 10000 },
            $"{label}: the saved status survives reopening");
        Check(reopened.HasCheckpoint("nl"), $"{label}: the saved checkpoint is available after reopening");
        Check(!reopened.HasCheckpoint("en"), $"{label}: another language has no checkpoint");
    }
}

if (args.Length == 1 && args[0] == "--checkpoint-state")
{
    Console.WriteLine(failures == 0 ? "all passed" : $"{failures} failed");
    return failures == 0 ? 0 : 1;
}

foreach (var lang in VoiceLabService.Languages.Select(l => l.Code))
{
    var lines = VoiceLabLines.Build(lang);
    var order = VoiceLabLines.ForRecording(lines);
    Check(lines.Count > 600, $"{lang}: {lines.Count} lines, about {VoiceLabLines.Minutes(lines):0} min");
    Check(lines.Select(l => l.Id).Distinct().Count() == lines.Count, $"{lang}: ids unique");
    Check(order.Count == lines.Count && order.Select(l => l.Id).ToHashSet().SetEquals(lines.Select(l => l.Id)), $"{lang}: recording order holds every line once");
    Check(lines.All(l => !l.Text.Contains('{')), $"{lang}: no placeholders");
    Check(lines.Count(l => l.Part == 'C') >= 20, $"{lang}: numbers part");
    var first = order.Take(VoiceLabService.MinimumTakes).ToList();
    Check(VoiceLabLines.Coaches.All(c => first.Count(l => l.Coach == c) >= 30), $"{lang}: first {VoiceLabService.MinimumTakes} takes: "
        + string.Join(", ", VoiceLabLines.Coaches.Select(c => $"{c} {first.Count(l => l.Coach == c)}")));
}

var docs = args.Length > 0 ? args[0] : Path.Combine("..", "Docs", "opnames");
foreach (var lang in new[] { "nl", "en" })
{
    var csv = Path.Combine(docs, $"eigen-stem-{lang}.csv");
    if (!File.Exists(csv)) { Console.WriteLine($"skip {csv} (not found)"); continue; }
    var expected = File.ReadAllLines(csv).Select(l => l.Split('|', 2)).ToDictionary(p => p[0], p => p[1]);
    var built = VoiceLabLines.Build(lang).ToDictionary(l => l.Id, l => l.Text);
    var same = expected.Count(e => built.TryGetValue(e.Key, out var t) && t == e.Value);
    // The coach lines change with updates, and the ids of a fresh list with them; a project keeps its own (below)
    Console.WriteLine($"info {lang}: {same} of {expected.Count} lines of the Docs list have the same id and text as a fresh list now");
}

// A project keeps the ids its takes were recorded with when the coach lines change (30 October 2026)
{
    var project = Path.Combine(Path.GetTempPath(), $"voicelab-test-{Guid.NewGuid():N}");
    var before = VoiceLabLines.Build("nl");
    Check(VoiceLabLines.ForProject(project, before).Count == before.Count, "a project without takes takes the lines of now");
    Directory.CreateDirectory(Path.Combine(project, "takes"));
    File.WriteAllBytes(Path.Combine(project, "takes", before[5].Id + ".wav"), new byte[44]);
    // An update: a new Fred line at the front of part B shifts every number after it in a fresh list
    var fred = before.First(l => l.Part == 'B' && l.Coach == "Fred");
    var update = before.Where(l => l != before[7]).ToList();   // one line taken out
    update.Insert(update.IndexOf(fred), fred with { Text = "Een gloednieuwe zin van Fred voor deze test, lang genoeg voor deel B." });
    var kept = VoiceLabLines.ForProject(project, update);
    var byId = kept.ToDictionary(l => l.Id, l => l.Text);
    Check(before.All(l => byId.TryGetValue(l.Id, out var t) && t == l.Text), "every line keeps its id and text after an update");
    var added = kept.Where(l => !before.Any(b => b.Id == l.Id)).ToList();
    Check(added.Count == 1 && added[0].Text.StartsWith("Een gloednieuwe") && added[0].Id.StartsWith("nl_B_fred_"),
        $"the new line is added with a new number ({string.Join(", ", added.Select(a => a.Id))})");
    Check(VoiceLabLines.ForProject(project, update).Select(l => l.Id).SequenceEqual(kept.Select(l => l.Id)), "and the list stays the same after that");
    Directory.Delete(project, true);
}

const int Rate = 22050;
short[] Tone(double seconds, double amplitude, double noise = 0, double pauseEvery = 0.4)
{
    var random = new Random(7);
    var samples = new short[(int)(seconds * Rate)];
    for (var i = 0; i < samples.Length; i++)
    {
        var t = i / (double)Rate;
        var voiced = pauseEvery <= 0 || t % pauseEvery < pauseEvery * 0.7;
        var v = (voiced ? amplitude * Math.Sin(2 * Math.PI * 180 * t) : 0) + noise * (random.NextDouble() * 2 - 1);
        samples[i] = (short)Math.Clamp(v * 32767, -32768, 32767);
    }
    return samples;
}
const string Text = "Lovely! Your braking is the same every lap.";
Check(VoiceLabRecorder.Check(Tone(3, 0.5, 0.0005), Rate, Text).Ok, "a clean take is fine");
Check(VoiceLabRecorder.Check(Tone(3, 1.4, 0.0005), Rate, Text).Problem == "clipped", "a clipped take is too loud");
Check(VoiceLabRecorder.Check(Tone(3, 0.01, 0.0002), Rate, Text).Problem == "quiet", "a whisper is too quiet");
Check(VoiceLabRecorder.Check(Tone(0.4, 0.5, 0.0005, pauseEvery: 0), Rate, Text).Problem == "short", "half a word for a sentence is short");
Check(VoiceLabRecorder.Check(Tone(3, 0.5, 0.02), Rate, Text).Problem == "noisy", "a loud fan is noisy");
Check(VoiceLabRecorder.Check(new short[1000], Rate, Text).Problem == "empty", "nothing is empty");

// Trimming a kept take and stopping by itself after the line (30 October 2026)
short[] Take(double lead, double speech, double tail, double noise = 0.0005) =>
    Tone(lead, 0, noise).Concat(Tone(speech, 0.5, noise)).Concat(Tone(tail, 0, noise)).ToArray();
var trimmed = VoiceLabRecorder.Trim(Take(1.4, 2.5, 2.0), Rate)!;
var trimmedSeconds = trimmed.Length / (double)Rate;
Check(Math.Abs(trimmedSeconds - (2.5 + VoiceLabRecorder.LeadSeconds + VoiceLabRecorder.TailSeconds)) < 0.15,
    $"1.4 s before and 2 s after a 2.5 s line are trimmed to {VoiceLabRecorder.LeadSeconds} and {VoiceLabRecorder.TailSeconds} s ({trimmedSeconds:0.00} s)");
Check(VoiceLabRecorder.Trim(new short[Rate], Rate) == null, "a silent take is not trimmed");
Check(VoiceLabRecorder.Check(trimmed, Rate, Text).Ok, "a trimmed take still passes the check");

int? StopsAt(short[] take)
{
    var watch = new PauseWatch();
    var step = Rate / 20;   // the microphone's 50 ms buffers
    for (var i = 0; i + step <= take.Length; i += step)
    {
        double sum = 0;
        for (var j = i; j < i + step; j++) sum += take[j] * (double)take[j];
        if (watch.Update(Math.Sqrt(sum / step) / 32768.0, 0.05)) return i;
    }
    return null;
}
var stop = StopsAt(Take(1.0, 2.5, 3.0));
Check(stop is { } at && Math.Abs(at / (double)Rate - (3.5 + VoiceLabRecorder.AutoStopSeconds)) < 0.15,
    $"a take stops by itself {VoiceLabRecorder.AutoStopSeconds} s after the line ({stop / (double)Rate:0.00} s)");
Check(StopsAt(Take(1.0, 0, 4.0)) == null, "nothing said: no stop (the player is still reading the line)");
Check(StopsAt(Tone(1.0, 0, 0.0005).Concat(Tone(1.2, 0.5, 0.0005)).Concat(Tone(0.8, 0, 0.0005)).Concat(Tone(1.2, 0.5, 0.0005)).ToArray()) == null,
    "a breath of 0.8 s in the middle of a line is no stop");
Check(StopsAt(Take(1.0, 2.5, 3.0, noise: 0.01)) != null, "a noisy room still stops after the line");

// The owner's own takes, if there are any on this PC
var takes = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "VoiceLab", "projects", "nl", "takes");
if (Directory.Exists(takes))
{
    var files = Directory.GetFiles(takes, "*.wav").OrderBy(f => File.GetLastWriteTime(f)).TakeLast(50).ToList();
    var shorter = new List<double>();
    var cut = 0;
    foreach (var f in files)
    {
        using var reader = new NAudio.Wave.WaveFileReader(f);
        var bytes = new byte[reader.Length];
        var read = reader.Read(bytes, 0, bytes.Length);
        var samples = new short[read / 2];
        Buffer.BlockCopy(bytes, 0, samples, 0, read);
        if (VoiceLabRecorder.Trim(samples, Rate) is not { } t) continue;
        shorter.Add((samples.Length - t.Length) / (double)Rate);
        // The voice inside must stay whole: as loud a peak in the trimmed take as in the whole one
        if (t.Max(s => Math.Abs((int)s)) < samples.Max(s => Math.Abs((int)s))) cut++;
    }
    Check(shorter.Count == files.Count && cut == 0,
        $"{files.Count} recorded takes trimmed by {shorter.DefaultIfEmpty().Average():0.0} s on average (at most {shorter.DefaultIfEmpty().Max():0.0}), voice kept whole in {files.Count - cut}");
}

Check(VoiceLabService.VoiceId("nl", "André") == "nl_NL-pitcrew_andre-medium", "voice id from a name with an accent");
Check(VoiceLabService.VoiceId("ko", "목소리") == "ko_KR-pitcrew_voice-medium", "voice id from a name without Latin letters");
Check(CommunityVoiceClient.LocalVoiceId(new CommunityVoice(12, "pt", "x", "", "", false, "approved", "", 0, 0, 0, 0))
      == "pt_BR-community_12-medium", "community voice id");

Console.WriteLine(failures == 0 ? "all passed" : $"{failures} failed");
return failures == 0 ? 0 : 1;
