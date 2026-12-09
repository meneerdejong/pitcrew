// Offline checks of the actual queued delivery and provider requests; no speech models, audio device or API key needed.
using System.Collections;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Ai;
using PitCrewSharp.Services.Localization;

Environment.SetEnvironmentVariable(AppLog.FolderVariable,
    Path.Combine(Path.GetTempPath(), "pitcrew-replay-presentation-test-logs"));
int passed = 0, failed = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (ok) passed++; else failed++;
}
const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
static object[] Waiting(TtsService tts) =>
    ((IEnumerable)typeof(TtsService).GetField("_speechQueue", Private)!.GetValue(tts)!).Cast<object>().ToArray();
static T Value<T>(object request, string key) => (T)request.GetType().GetProperty(key)!.GetValue(request)!;

using (var tts = new TtsService())
{
    tts.SetCoachVoice("Fred", "supertonic:M4", 1.15f);
    tts.Voices["Fred"].Pitch = 0.98f;
    var saved = tts.Voices["Fred"];
    tts.Speak("A decisive moment.", "Fred", trigger: "lead_change");
    tts.Speak("The same event from a coach.", "Jack", trigger: "lead_change");
    tts.SpeakQueued("A story from this circuit.", "Fred", trigger: "history_fact");
    var waiting = Waiting(tts);
    float Speed(string text) => Value<float>(waiting.Single(r => Value<string>(r, "Text") == text), "SpeedMultiplier");
    float action = Speed("A decisive moment.");
    float otherCoach = Speed("The same event from a coach.");
    float story = Speed("A story from this circuit.");
    Check("Fred's decisive action has more pace than his historical story", action > 1 && story < 1);
    Check("Jack keeps his normal delivery for the same trigger", otherCoach == 1);
    Check("Jack's praise gets a little pace, his advice and Carlo keep theirs",
        CommentaryDelivery.SpeedMultiplier("Jack", "personal_best") > 1 && CommentaryDelivery.SpeedMultiplier("Jack", "cc_rv_brake_early") == 1
        && CommentaryDelivery.SpeedMultiplier("Carlo", "personal_best") == 1);
    Check("queueing delivery preserves the user's chosen voice, speed and pitch",
        ReferenceEquals(saved, tts.Voices["Fred"]) && saved.Speed == 1.15f && saved.Pitch == 0.98f
        && saved.ModelFile == "supertonic:M4");

    var settingsFor = typeof(TtsService).GetMethod("SettingsFor", Private)!;
    var fast = (VoiceSettings)settingsFor.Invoke(tts, new object[] { "Fred", action })!;
    var relaxed = (VoiceSettings)settingsFor.Invoke(tts, new object[] { "Fred", story })!;
    Check("synthesis receives different speeds with the same voice and pitch",
        fast.Speed > relaxed.Speed && fast.ModelFile == saved.ModelFile && relaxed.ModelFile == saved.ModelFile
        && fast.Pitch == saved.Pitch && relaxed.Pitch == saved.Pitch && saved.Speed == 1.15f);
    var prefetchKey = typeof(TtsService).GetMethod("PrefetchKey", Private)!;
    Check("prefetched audio for another delivery cannot be reused for the same words",
        !Equals(prefetchKey.Invoke(tts, new object[] { "Fred", fast, "Same words." }),
            prefetchKey.Invoke(tts, new object[] { "Fred", relaxed, "Same words." })));
    tts.Stop();
    typeof(TtsService).GetMethod("Requeue", Private)!.Invoke(tts, new object?[] { "Rest of the call.", "Fred", action, null });
    var resumed = Waiting(tts).Single();
    Check("an interrupted call resumes with its original delivery",
        Value<bool>(resumed, "Resumed") && Value<float>(resumed, "SpeedMultiplier") == action);
    Check("ordinary lines and unknown events retain the chosen pace",
        CommentaryDelivery.SpeedMultiplier(null) == 1 && CommentaryDelivery.SpeedMultiplier("not-an-event") == 1);
}

// The coaches by importance (the owner, 26 October 2026): Jack, then Carlo, then Fred. A more important coach goes first and
// fades a less important one out, who comes back after.
using (var tts = new TtsService())
{
    void Set(string field, object value) => typeof(TtsService).GetField(field, Private)!.SetValue(tts, value);
    T Get<T>(string field) => (T)typeof(TtsService).GetField(field, Private)!.GetValue(tts)!;
    string[] Texts() => Waiting(tts).Select(r => Value<string>(r, "Text")).ToArray();

    tts.Speak("Fred one.", "Fred"); tts.Speak("Carlo one.", "Carlo"); tts.Speak("Jack one.", "Jack");
    Check("waiting lines go by importance: Jack, Carlo, Fred", Texts().SequenceEqual(new[] { "Jack one.", "Carlo one.", "Fred one." }));
    tts.Stop();

    Set("_isSpeaking", true); Set("_speakingRank", 1);
    var fredPlaying = new CancellationTokenSource(); Set("_playbackCts", fredPlaying);
    tts.Speak("Box this lap.", "Carlo");
    Check("Carlo's line fades Fred out (350 ms) to bring him back after",
        fredPlaying.IsCancellationRequested && Get<int>("_cancelFadeMs") == 350 && Get<bool>("_resumeCancelled"));
    tts.Speak("Fred later.", "Fred");
    typeof(TtsService).GetMethod("Requeue", Private)!.Invoke(tts, new object?[] { "Rest of Fred.", "Fred", 1f, null });
    Check("the rest of Fred's line comes right after Carlo's, before Fred's next line",
        Texts().SequenceEqual(new[] { "Box this lap.", "Rest of Fred.", "Fred later." }));

    Set("_speakingRank", 2);
    var carloPlaying = new CancellationTokenSource(); Set("_playbackCts", carloPlaying);
    tts.Speak("Fred on top.", "Fred");
    Check("a less important coach never cuts in", !carloPlaying.IsCancellationRequested);
    tts.Speak("Jack on top.", "Jack");
    Check("Jack cuts in on Carlo too", carloPlaying.IsCancellationRequested);
    Set("_isSpeaking", false);
    tts.Stop();
}

using (var tts = new TtsService())
{
    var generation = typeof(TtsService).GetField("_speechGeneration", Private)!;
    var begin = typeof(TtsService).GetMethod("BeginPlayback", Private)!;
    long dequeued = (long)generation.GetValue(tts)!;
    tts.Stop();
    Check("a replay pause between dequeue and playback prevents the old line from starting",
        begin.Invoke(tts, new object[] { dequeued, false, false, 1 }) == null && !tts.IsSpeaking);
    typeof(TtsService).GetMethod("Requeue", Private)!.Invoke(tts,
        new object[] { "Old interrupted replay line.", "Fred", 1f, dequeued });
    Check("an old interrupted generation cannot requeue after a replay pause", Waiting(tts).Length == 0);
    var current = (CancellationTokenSource)begin.Invoke(tts,
        new object[] { (long)generation.GetValue(tts)!, false, false, 1 })!;
    Check("a new generation can register its playback normally", !current.IsCancellationRequested && tts.IsSpeaking);
    tts.Stop();
    Check("a pause after playback registration cancels that line too", current.IsCancellationRequested && !tts.IsSpeaking);
    var diagnostics = new List<string>();
    tts.OnDiagnostic += (_, text) => diagnostics.Add(text);
    var play = (Task)typeof(TtsService).GetMethod("PlayWavAsync", Private)!.Invoke(tts,
        new object[] { Array.Empty<byte>(), 1f, current.Token, 0 })!;
    await play;
    Check("already cancelled audio returns before reading a WAV or opening a device", diagnostics.Count == 0);
}

LocalizationService.Instance.SetLanguage("nl");
foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
{
    using var handler = new SnapshotHandler();
    using var service = new AiChatService(handler);
    service.Configure("openai", "offline-test-key");
    service.SetCustomPrompt(coach, "PERSONALITY: custom coach personality.");
    string snapshot = "AMS2 replay; viewed driver: Alex; lap 17; rain: unknown; tyre temperatures: unavailable.";
    var context = AiChatService.ReplayContext(coach, snapshot);
    var result = await service.ChatWithToolsAsync(coach, "Explain this moment.", Array.Empty<AiTool>(),
        context: context, remember: false);
    var prompt = handler.SystemPrompt;
    Check($"{coach}'s actual provider request contains the replay snapshot and Dutch answer language",
        !result.Failed && prompt.Contains(snapshot) && prompt.Contains("Antwoord in Nederlands."));
    Check($"{coach} receives replay evidence and continuity boundaries",
        prompt.Contains("Live-session memory, live telemetry") && prompt.Contains("Unknown fields stay unknown")
        && prompt.Contains("A replay seek or camera change can break continuity"));
    if (coach == "Jack")
        Check("Jack explains a past action and future alternative without live countdowns",
            prompt.Contains("retrospectively") && prompt.Contains("future attempt") && prompt.Contains("Do not issue countdowns"));
    else if (coach == "Carlo")
        Check("Carlo requires measured evidence and explains the trade-off for a future run",
            prompt.Contains("measured behaviour retrospectively") && prompt.Contains("its trade-off")
            && prompt.Contains("rather than inventing values or settings"));
    else
    {
        Check("Fred keeps the broadcast role even with a custom personality",
            prompt.Contains("BROADCAST ROLE:") && prompt.Contains("sole race commentator")
            && prompt.Contains("every driver in the third person") && prompt.Contains(AiChatService.OwnVoice));
        Check("Fred gets dynamic delivery and factual-history rules",
            prompt.Contains("Match energy to the stakes") && prompt.Contains("name match does not identify a real racing driver")
            && prompt.Contains("Use only supplied, confirmed facts") && prompt.Contains("without revealing future results"));
    }
}

Console.WriteLine($"{passed} passed; {failed} failed.");
return failed == 0 ? 0 : 1;

sealed class SnapshotHandler : HttpMessageHandler
{
    public string SystemPrompt { get; private set; } = "";
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
        SystemPrompt = document.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"message":{"role":"assistant","content":"Dat verandert de uitgangspositie."},"finish_reason":"stop"}]}""",
                Encoding.UTF8, "application/json"),
        };
    }
}
