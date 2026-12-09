using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services;
using System.Reflection;
using System.Runtime.CompilerServices;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}

Check(TalkRoutePressRouter.Normalize(null, false) == "note" && TalkRoutePressRouter.Normalize(null, true) == "coaches"
    && TalkRoutePressRouter.Normalize("chat", false) == "chat", "Windows legacy preference and explicit route");
Check(!TalkRoutePressRouter.ShouldListen("note", false) && !TalkRoutePressRouter.ShouldListen("chat", false)
    && TalkRoutePressRouter.ShouldListen("coaches", false) && TalkRoutePressRouter.ShouldListen("note", true),
    "only coach route or a wake word permits transcription");
var route = "chat"; var channel = true; var transitions = new List<bool>(); var warnings = 0;
using (var router = new TalkRoutePressRouter(() => route, () => channel, transitions.Add, () => warnings++))
{
    Check(router.Handle(true), "channel diverts the note button to voice chat");
    route = "note"; channel = false;
    Check(router.Handle(false) && transitions.SequenceEqual(new[] { true, false }), "release returns to the original voice chat after route or channel changes");
    Check(!router.Handle(true) && !router.Handle(false), "note route keeps recording local");
    route = "chat";
    Check(!router.Handle(true) && !router.Handle(false) && warnings == 1, "chat without channel falls back to a local note");
    router.Handle(true); router.Handle(false);
    Check(warnings == 1, "missing channel warning occurs once");
    channel = true;
    Check(router.Handle(true) && router.Handle(true), "repeated press remains on the original destination");
}
Check(transitions.SequenceEqual(new[] { true, false, true, false }), "disposing while held releases voice chat");

// Exercise VoiceNoteService's real button path, stopping at the context hook before it opens an audio device.
static string ObserveButtonRoute(string before, string after)
{
    var currentRoute = before;
    var stored = new ConditionalWeakTable<VoiceNoteContext, Box>();
    var observed = "";
    using var press = new TalkRoutePressRouter(() => currentRoute, () => false, _ => { }, () => { });
    using var notes = new VoiceNoteService();
    notes.ContextProvider = () =>
    {
        var context = new VoiceNoteContext(); stored.Add(context, new Box(currentRoute)); return context;
    };
    notes.RouteButton = pressed =>
    {
        var decision = press.Decide(pressed);
        currentRoute = after; // The user changes settings after the decision and before ContextProvider.
        return TalkRoutePressRouter.ForNoteButton(decision, pressed, (context, selected) =>
        {
            stored.Remove(context); stored.Add(context, new Box(selected));
            observed = stored.GetValue(context, _ => new Box("missing")).Value;
            throw new ProbeFinished(); // No file or microphone is opened.
        });
    };
    var handler = typeof(VoiceNoteService).GetMethod("ButtonChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;
    try { handler.Invoke(notes, new object?[] { null, true }); }
    catch (TargetInvocationException e) when (e.InnerException is ProbeFinished) { }
    return observed;
}
var observed = ObserveButtonRoute("note", "coaches");
Check(observed == "note" && !TalkRoutePressRouter.ShouldListen(observed, false),
    "real note-button path preserves the press route across a settings change");
Check(ObserveButtonRoute("chat", "coaches") == "chat" && ObserveButtonRoute("coaches", "note") == "coaches",
    "the same route binding works for chat fallback and coach notes");

// The separate button and shared PTT currently share one pressed flag. Demonstrate the known limitation without audio.
using (var notes = new VoiceNoteService())
{
    notes.RouteButton = _ => new VoiceNoteButtonDecision(false, _ => throw new ProbeFinished());
    var handler = typeof(VoiceNoteService).GetMethod("ButtonChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var flag = typeof(VoiceNoteService).GetField("_pressed", BindingFlags.Instance | BindingFlags.NonPublic)!;
    try { handler.Invoke(notes, new object?[] { null, true }); }
    catch (TargetInvocationException e) when (e.InnerException is ProbeFinished) { }
    notes.SetPressed(true); // PTT goes down while the note button is still down.
    notes.SetPressed(false); // PTT up clears the one flag despite the other button remaining down.
    Check(!(bool)flag.GetValue(notes)!, "known limitation: either input release clears the shared pressed state");
}

sealed record Box(string Value);
sealed class ProbeFinished : Exception { }
