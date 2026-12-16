using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PitCrewSharp.App;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Services.Localization;

// The brake trainer's checks. See BrakeTrainerTest.csproj.
//   dotnet run --project tools\brake-trainer-test\BrakeTrainerTest [-- --render=<folder>] [--trace=<csv>] [--lang=nl]
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
string? Option(string name) => args.FirstOrDefault(a => a.StartsWith($"--{name}="))?[(name.Length + 3)..];

int passed = 0, failed = 0;
void Check(string name, bool ok, string detail = "")
{
    if (ok) { passed++; Console.WriteLine($"  PASS  {name}"); }
    else { failed++; Console.WriteLine($"  FAIL  {name} {detail}"); }
}
bool Near(float a, float b, float tol = 0.011f) => MathF.Abs(a - b) <= tol;

// ── A made-up pass: 400 m on the 2 m grid of a 1000 m track; on the brakes at 100 m, 90% held to 120 m, then bled off in a
//    straight line to nothing at 180 m (trail braking to the apex at 190 m)
var map = new TrackCornerMap { TrackLength = 1000f, Turns = { new TrackTurn { Number = 1, Start = 150, Apex = 190, End = 230, SegmentStart = 60 } } };
var window = new TraceWindow(0f, 201);
for (int i = 0; i < window.Count; i++)
{
    float u = i * SessionTrace.Step;
    window.Brake[i] = u < 100 ? 0f : u < 106 ? 0.9f * (u - 98) / 8f : u <= 120 ? 0.9f : u <= 180 ? 0.9f * (180 - u) / 60f : 0f;
    window.Speed[i] = u < 100 ? 60f : MathF.Max(25f, 60f - (u - 100) * 0.4f);
    window.Time[i] = u / 40f;
}
CornerRun Run(PressureBand? band, float peak = 0.9f, TraceWindow? w = null) => new()
{
    TurnNumber = 1, Valid = true, BrakePoint = 100, BrakeRelease = 182, PeakBrake = peak, ApexPoint = 190, Window = w ?? window,
    Pressure = band, CornerTime = 5f,
};

Console.WriteLine("== The target trace");
var trace = BrakeTrace.From(Run(new PressureBand(0.78f, 0.86f)), map, BrakeTraceSource.Own)!;
Check("a pass that braked has a trace", trace != null);
Check("the peak is Jack's spoken pressure (band 78-86% -> 80%)", Near(trace.Peak, 0.80f), $"{trace.Peak}");
Check("the trace's highest point is that peak", Near(trace.Target.Max(), 0.80f), $"{trace.Target.Max()}");
Check("it starts at the brake point", Near(trace.Start, 100f, 0.01f) && Near(trace.Length, 82f, 0.01f), $"{trace.Start} {trace.Length}");
Check("the green zone is the slack plus half the band (9 points)", Near(trace.Tolerance, 0.09f, 0.001f), $"{trace.Tolerance}");
Check("trail braking: the target bleeds off toward the apex",
    trace.TargetAt(15) > trace.TargetAt(40) && trace.TargetAt(40) > trace.TargetAt(60) && trace.TargetAt(78) < 0.12f,
    $"{trace.TargetAt(15):F2} {trace.TargetAt(40):F2} {trace.TargetAt(60):F2} {trace.TargetAt(78):F2}");
Check("outside the zone the target is nothing", trace.TargetAt(-1) == 0 && trace.TargetAt(83) == 0);
var noBand = BrakeTrace.From(Run(null, 0.83f), map, BrakeTraceSource.Own)!;
Check("one quick pass only: its own peak, rounded as Jack says it (83% -> 85%)", Near(noBand.Peak, 0.85f) && Near(noBand.Tolerance, 0.06f, 0.001f),
    $"{noBand.Peak} {noBand.Tolerance}");
var wide = BrakeTrace.From(Run(new PressureBand(0.55f, 0.90f)), map, BrakeTraceSource.Own)!;
Check("quick passes far apart: the zone is wide, but no wider than 15 points", Near(wide.Tolerance, BrakeTrace.MaxTolerance, 0.001f), $"{wide.Tolerance}");
var fromBefore = Run(null);
fromBefore.Window = null;
Check("a pass from an earlier session (no trace) gives none", BrakeTrace.From(fromBefore, map, BrakeTraceSource.Own) == null);
Check("a pass that did not brake gives none",
    BrakeTrace.From(new CornerRun { TurnNumber = 1, Window = window, ApexPoint = 190 }, map, BrakeTraceSource.Own) == null);
Check("Spoken rounds to 5 percent", Near(BrakeTrace.Spoken(0.82f), 0.80f) && Near(BrakeTrace.Spoken(0.83f), 0.85f) && Near(BrakeTrace.Spoken(0.01f), 0.05f));

Console.WriteLine("\n== The meter along the lap");
var trainer = new BrakeTrainer();
var traces = new[] { trace };
Check("far from the corner: nothing", trainer.Follow(traces, map, 20f, 60f, 0f, 0f) == null);
var approach = trainer.Follow(traces, map, 60f, 60f, 0f, 0.1f);
Check("a second or so before the brake point: the approach, with the peak to come",
    approach is { Phase: BrakeMeterPhase.Approach } a0 && Near(a0.Target, 0.80f) && a0.Verdict == 0 && a0.Progress > 0.4f && a0.Progress < 0.7f,
    $"{approach}");
Check("on the brakes before the brake point: too early (red)", trainer.Follow(traces, map, 90f, 60f, 0.4f, 0.2f)?.Verdict == 1);
var atPeak = trainer.Follow(traces, map, 110f, 55f, 0.8f, 0.3f);
Check("at the peak, on 80%: in the green", atPeak is { Phase: BrakeMeterPhase.Braking, Verdict: 0 } p0 && Near(p0.Target, 0.80f), $"{atPeak}");
Check("at the peak, on 50%: under the zone", trainer.Follow(traces, map, 112f, 55f, 0.5f, 0.31f)?.Verdict == -1);
Check("at the peak, on 100%: over the zone", trainer.Follow(traces, map, 114f, 55f, 1.0f, 0.32f)?.Verdict == 1);
var bleed = trainer.Follow(traces, map, 145f, 45f, 0.45f, 0.5f);
Check("in the bleed-off: the zone is lower and the arrow points down",
    bleed is { Phase: BrakeMeterPhase.Braking } b0 && b0.Target < 0.6f && b0.Next < b0.Target && b0.Verdict == 0, $"{bleed}");
Check("still on 80% in the bleed-off: over the zone (release more)", trainer.Follow(traces, map, 150f, 45f, 0.8f, 0.55f)?.Verdict == 1);

// A whole pass scored: 40 frames through the zone, the first 30 in it, the last 10 well over it
var scorer = new BrakeTrainer();
float clock = 10f;
for (int i = 0; i < 40; i++)
{
    float d = 100f + i * 2f;
    float x = d - 100f;
    float target = trace.TargetAt(x);
    scorer.Follow(traces, map, d, 50f, i < 30 ? target : Math.Min(1f, target + 0.3f), clock += 0.05f);
}
var result = scorer.Follow(traces, map, 200f, 30f, 0f, clock += 0.05f);
Check("after the release: the result, 75% in the green", result is { Phase: BrakeMeterPhase.Result } r0 && Near(r0.Score, 0.75f, 0.01f), $"{result}");
Check("the result stays for a moment", scorer.Follow(traces, map, 210f, 30f, 0f, clock + 1f)?.Phase == BrakeMeterPhase.Result);
Check("then the meter goes", scorer.Follow(traces, map, 220f, 30f, 0f, clock + BrakeTrainer.ResultSeconds + 0.1f) == null);

// Across the line: a brake point 20 m before it, the zone 60 m long
var lineTrace = new BrakeTrace { Turn = 9, Start = 980f, Length = 60f, Target = Enumerable.Range(0, 31).Select(i => 0.9f - i * 0.03f).ToArray(), Peak = 0.9f, Tolerance = 0.06f };
var across = new BrakeTrainer().Follow(new[] { lineTrace }, map, 10f, 40f, 0.6f, 0f);
Check("a braking zone across the line is followed past it", across is { Phase: BrakeMeterPhase.Braking, Turn: 9 } c0 && Near(c0.Target, 0.9f - 15 * 0.03f, 0.02f), $"{across}");
var beforeLine = new BrakeTrainer().Follow(new[] { lineTrace }, map, 960f, 40f, 0f, 0f);
Check("and its approach before the line", beforeLine?.Phase == BrakeMeterPhase.Approach);

// The engine's source choice: the driver's own pass before the reference
var own = BrakeTrace.From(Run(null), map, BrakeTraceSource.Own)!;
Check("an own pass is marked as the driver's", own.Source == BrakeTraceSource.Own);

// LMU's lap distance jumping back into a zone just finished: no second pass of it, no second result
var jumpy = new BrakeTrainer();
float jt = 30f;
for (float d = 100f; d <= 190f; d += 2f, jt += 0.05f) jumpy.Follow(traces, map, d, 30f, 0.5f, jt);
var backInto = jumpy.Follow(traces, map, 170f, 30f, 0.5f, jt + 0.05f);
Check("the lap distance jumping back into a zone just finished: still its result, not a new pass",
      backInto is { Phase: BrakeMeterPhase.Result }, $"{backInto}");
jumpy.Follow(traces, map, 500f, 60f, 0f, jt + 10f);   // on down the lap
Check("a lap later the zone is followed again", jumpy.Follow(traces, map, 1110f % 1000f, 50f, 0.8f, jt + 30f)?.Phase == BrakeMeterPhase.Braking);

Console.WriteLine("\n== The beeps");
// A drive at a steady speed toward the brake point at 100 m, 60 frames a second: when each count-down beep reaches the ear
List<(int Count, float At)> Drive(float speed, float latency, float from = 0f, float to = 1000f, float brake = 0f, bool hold = false,
                                  int laps = 1, int moveEvery = 1)
{
    var tr = new BrakeTrainer();
    var beeper = new BrakeBeeper { Latency = latency };
    var heard = new List<(int, float)>();
    float dt = 1f / 60f, time = 0f, shown = from;
    int frame = 0;
    for (int lap = 0; lap < laps; lap++)
        for (float d = from; d < to; d += speed * dt, time += dt, frame++)
        {
            if (frame % moveEvery == 0) shown = d;   // a game that moves the car fewer times a second than it sends frames
            tr.Follow(traces, map, shown % map.TrackLength, speed, brake, time);
            foreach (var b in beeper.Count(tr.NextBrake, speed, brake, hold, time)) heard.Add((b.Count, time + b.Delay + latency));
        }
    return heard;
}
float BrakePointAt(float speed, float from = 0f) => (100f - from) / speed;
var beeps = Drive(50f, 0f);
Check("four beeps count down to the brake point", beeps.Select(b => b.Count).SequenceEqual(new[] { 1, 2, 3, 4 }), string.Join(",", beeps));
Check("the fourth is on the brake point (within 5 ms)", beeps.Count == 4 && MathF.Abs(beeps[3].At - BrakePointAt(50f)) < 0.005f,
      beeps.Count == 4 ? $"{beeps[3].At - BrakePointAt(50f):F4} s" : "");
Check("evenly spaced, half a second apart", beeps.Count == 4
      && beeps.Zip(beeps.Skip(1)).All(p => MathF.Abs(p.Second.At - p.First.At - BrakeBeeper.CountSpacing) < 0.005f));
var slow = Drive(25f, 0f);
Check("at half the speed they still land on the brake point", slow.Count == 4 && MathF.Abs(slow[3].At - BrakePointAt(25f)) < 0.005f);
var late = Drive(50f, 0.15f);
Check("sent early by the time to the ear, heard on the brake point", late.Count == 4 && MathF.Abs(late[3].At - BrakePointAt(50f)) < 0.005f,
      late.Count == 4 ? $"{late[3].At - BrakePointAt(50f):F4} s" : "");
var shortStraight = Drive(50f, 0f, from: 70f);   // in view 0.6 s before the brake point
Check("a brake point seen late: only the beeps still in time, never a late one",
      shortStraight.Select(b => b.Count).SequenceEqual(new[] { 3, 4 }) && MathF.Abs(shortStraight[^1].At - BrakePointAt(50f, 70f)) < 0.005f,
      string.Join(",", shortStraight));
var steps = Drive(50f, 0f, moveEvery: 12);   // the lap distance 5 times a second (LMU), the frames 60
Check("the lap distance moving 5 times a second: still on the brake point (within 20 ms)",
      steps.Count == 4 && MathF.Abs(steps[3].At - BrakePointAt(50f)) < 0.02f, steps.Count == 4 ? $"{steps[3].At - BrakePointAt(50f):F4} s" : string.Join(",", steps));
Check("the spotter talking: no beeps", Drive(50f, 0f, hold: true).Count == 0);
Check("already on the brakes: no beeps", Drive(50f, 0f, brake: 0.4f).Count == 0);
Check("every lap again", Drive(50f, 0f, laps: 3).Count(b => b.Count == 4) == 3);

Check("a target of 100% is the held tone", BrakeBeeper.IntervalFor(1f) == 0f);
Check("harder is faster", BrakeBeeper.IntervalFor(0.9f) < BrakeBeeper.IntervalFor(0.6f) && BrakeBeeper.IntervalFor(0.6f) < BrakeBeeper.IntervalFor(0.3f),
      $"{BrakeBeeper.IntervalFor(0.9f)} {BrakeBeeper.IntervalFor(0.6f)} {BrakeBeeper.IntervalFor(0.3f)}");
Check("bled off to the release: silent", BrakeBeeper.IntervalFor(0.05f) == null);
Check("no rhythm before the brake point", BrakeBeeper.Interval(trainer.Follow(traces, map, 60f, 50f, 0f, 9f)) == null);
// Through the made-up zone: the rhythm follows the target down, and stops at the release
var rhythm = new List<float?>();
var zone = new BrakeTrainer();
for (float d = 100f; d < 200f; d += 1f) rhythm.Add(BrakeBeeper.Interval(zone.Follow(traces, map, d, 40f, 0.5f, 20f + d / 40f)));
var sounding = rhythm.Where(r => r != null).Select(r => r!.Value).ToList();
Check("through the zone the beeps slow down as the target bleeds off", sounding.Count > 20
      && sounding.Skip(sounding.IndexOf(sounding.Min())).Zip(sounding.Skip(sounding.IndexOf(sounding.Min()) + 1)).All(p => p.Second >= p.First - 1e-4f));
Check("and stop at the release", rhythm[^1] == null && rhythm.Take(10).All(r => r != null));

// The sound: a beep where it was put, the held tone, the rhythm, softer under a coach
float[] Play(PitCrewSharp.Services.BrakeBeepVoice voice, float seconds)
{
    var buffer = new float[(int)(seconds * PitCrewSharp.Services.BrakeBeepVoice.SampleRate)];
    for (int at = 0; at < buffer.Length; at += 512) voice.Read(buffer, at, Math.Min(512, buffer.Length - at));
    return buffer;
}
int rate = PitCrewSharp.Services.BrakeBeepVoice.SampleRate;
var one = new PitCrewSharp.Services.BrakeBeepVoice { Volume = 1f };
one.Count(4, 0.1f);
var oneOut = Play(one, 0.5f);
int first = Array.FindIndex(oneOut, v => MathF.Abs(v) > 1e-4f);
Check("a beep put 100 ms ahead sounds at 100 ms", Math.Abs(first - rate / 10) <= 2, $"{first * 1000f / rate:F1} ms");
Check("and is quiet again after it", oneOut.Skip(rate * 3 / 10).All(v => v == 0f));
float Rms(float[] xs) => MathF.Sqrt(xs.Average(v => v * v));
var held = new PitCrewSharp.Services.BrakeBeepVoice { Volume = 1f, StaleSeconds = 10f };
held.SetRate(0f);
var heldOut = Play(held, 1f);
Check("the held tone does not stop", heldOut.Skip(rate / 100).Chunk(rate / 100).All(c => Rms(c) > 0.05f));
var pulses = new PitCrewSharp.Services.BrakeBeepVoice { Volume = 1f, StaleSeconds = 10f };
pulses.SetRate(0.25f);
var pulseOut = Play(pulses, 1f);
int starts = 0;
for (int i = 1; i < pulseOut.Length; i++) if (pulseOut[i - 1] == 0f && pulseOut[i] != 0f) starts++;
Check("a rhythm of 0.25 s is four beeps a second", starts == 4, $"{starts}");
var ducked = new PitCrewSharp.Services.BrakeBeepVoice { Volume = 1f, Ducked = () => true, StaleSeconds = 10f };
ducked.SetRate(0f);
var duckedOut = Play(ducked, 1f);
Check("softer while a coach speaks", Rms(duckedOut.Skip(rate / 2).ToArray()) < Rms(heldOut.Skip(rate / 2).ToArray()) * 0.4f);
float Balanced(float balance)
{
    var v = new PitCrewSharp.Services.BrakeBeepVoice { Volume = 1f, Balance = balance, StaleSeconds = 10f };
    v.SetRate(0f);
    return Rms(Play(v, 0.5f).Skip(rate / 10).ToArray());
}
Check("the beep volume: half is half as loud, 200% twice", MathF.Abs(Balanced(0.5f) / Balanced(1f) - 0.5f) < 0.01f && MathF.Abs(Balanced(2f) / Balanced(1f) - 2f) < 0.02f,
      $"{Balanced(0.5f)} {Balanced(1f)} {Balanced(2f)}");
var loud = new PitCrewSharp.Services.BrakeBeepVoice { Volume = 2f, Balance = 2f };
loud.SetRate(0f);
Check("never louder than the coach voices' ceiling", Play(loud, 0.5f).Max(MathF.Abs) <= PitCrewSharp.Services.VoiceOutput.Ceiling);
// The game closed in a braking zone (LMU, 13 December): no frame says "stop", the held tone must stop by itself
var orphan = new PitCrewSharp.Services.BrakeBeepVoice { Volume = 1f };
orphan.SetRate(0f);
var orphanOut = Play(orphan, 1.5f);
Check("no frames for half a second: the beeps stop by themselves",
      Rms(orphanOut.Take(rate / 4).ToArray()) > 0.05f && orphanOut.Skip(rate * 6 / 10).All(v => v == 0f));
var fed = new PitCrewSharp.Services.BrakeBeepVoice { Volume = 1f };
var fedOut = new float[rate];
for (int at = 0; at < fedOut.Length; at += 800) { fed.SetRate(0f); fed.Read(fedOut, at, Math.Min(800, fedOut.Length - at)); }
Check("while frames keep coming the held tone goes on", fedOut.Skip(rate / 100).Chunk(rate / 100).All(c => Rms(c) > 0.05f));

Console.WriteLine("\n== What the driver did in a zone (Jack's word after it)");
BrakeZoneResult? Zone(Func<float, float, float> foot, float startAt = 60f)
{
    var tr = new BrakeTrainer();
    BrakeZoneResult? got = null;
    tr.ZoneFinished += z => got = z;
    float now = 0f;
    for (float d = startAt; d < 260f; d += 2f, now += 0.05f)
        tr.Follow(traces, map, d, 40f, foot(d, d - 100f), now);
    return got;
}
float Ideal(float x) => x < 0 ? 0f : trace.TargetAt(x);
var spotOn = Zone((d, x) => Ideal(x));
Check("on the target all through: good", spotOn is { Verdict: BrakeZoneVerdict.Good } && spotOn.Score > 0.9f, $"{spotOn}");
var early = Zone((d, x) => d >= 76f && x < 0 ? 0.8f : Ideal(x));
Check("on the brakes 24 m early and staying on: early, by about that much",
      early is { Verdict: BrakeZoneVerdict.Early } && Near(early.EarlyMetres ?? 0, 24f, 2.1f), $"{early}");
var dab = Zone((d, x) => d is >= 70f and < 74f ? 0.5f : Ideal(x));
Check("a dab long before, then on the brake point: not early", dab is { EarlyMetres: null }, $"{dab}");
var lateZone = Zone((d, x) => x < 14f ? 0f : Ideal(x));
Check("on the brakes 14 m after the brake point: late", lateZone is { Verdict: BrakeZoneVerdict.Late } && Near(lateZone.LateMetres ?? 0, 14f, 2.1f), $"{lateZone}");
var soft = Zone((d, x) => x >= 0 && x < 30f ? 0.45f : Ideal(x));
Check("half the pressure at the start: soft", soft is { Verdict: BrakeZoneVerdict.Soft }, $"{soft}");
var hard = Zone((d, x) => x >= 0 && x < 30f ? 1f : Ideal(x));
Check("full pressure where 80% is asked: hard", hard is { Verdict: BrakeZoneVerdict.Hard }, $"{hard}");
var letGo = Zone((d, x) => x >= 35f ? 0f : Ideal(x));
Check("off the brake halfway to the apex: released too early", letGo is { Verdict: BrakeZoneVerdict.ReleaseEarly }, $"{letGo}");
var held2 = Zone((d, x) => x >= 35f && x <= 82f ? 0.8f : Ideal(x));
Check("80% held to the release: released too late", held2 is { Verdict: BrakeZoneVerdict.ReleaseLate }, $"{held2}");
Check("a corner taken without the brake: no result", Zone((d, x) => 0f) == null);

// ── The line to the sound card repairs itself: dropped by another program it kept saying "playing" and stayed silent (16 December 2026)
{
    Environment.SetEnvironmentVariable("PITCREW_LOG_DIR", Path.Combine(Path.GetTempPath(), "pitcrew-brake-trainer-test"));
    var made = new List<FakeOutput>();
    bool refuse = false;
    using var cues = new PitCrewSharp.Services.CuePlayer(device =>
    {
        if (refuse) throw new InvalidOperationException("AlreadyAllocated calling waveOutOpen");
        var output = new FakeOutput(device);
        lock (made) made.Add(output);
        return output;
    });
    int Made() { lock (made) return made.Count; }
    bool Wait(Func<bool> until) { for (int i = 0; i < 80 && !until(); i++) Thread.Sleep(100); return until(); }
    int forgotten = 0;
    cues.Attach(new PitCrewSharp.Services.BrakeBeepVoice(), () => forgotten++);
    cues.EnsureStarted(0);
    for (int i = 0; i < 25; i++) { cues.EnsureStarted(0); Thread.Sleep(100); }
    Check("a line the sound card reads stays as it is", Made() == 1 && cues.Ready, $"{Made()} opened");
    refuse = true;
    made[0].Dead = true;
    Check("a line the sound card dropped is let go", Wait(() => !cues.Ready) && made[0].Disposed);
    cues.EnsureStarted(0);
    Check("while the card is taken there is no line", !cues.Ready && Made() == 1);
    int before = forgotten;
    refuse = false;
    Check("the line comes back by itself when the card is free", Wait(() => cues.Ready && Made() == 2), $"{Made()} opened");
    Check("beeps asked while it was dead are forgotten", forgotten == before + 1, $"{forgotten - before}");
    cues.EnsureStarted(3);
    Check("another device opens at once", cues.Ready && Made() == 3 && made[2].Device == 3);
}

Console.WriteLine($"\n{passed} passed, {failed} failed.");

if (Option("render") is { } renderDir)
{
    Directory.CreateDirectory(renderDir);
    var lang = Option("lang") ?? "en";
    var csv = Option("trace");
    Exception? error = null;
    var thread = new Thread(() =>
    {
        try { Render(renderDir, lang, trace, csv); }
        catch (Exception ex) { error = ex; }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
    if (error != null) { Console.WriteLine(error); return 1; }
}
return failed == 0 ? 0 : 1;

// ── Pictures: the meter as the HUD draws it, on the HUD's background ──
static void Render(string dir, string lang, BrakeTrace trace, string? csv)
{
    LocalizationService.Instance.SetLanguage(lang);
    var map = new TrackCornerMap { TrackLength = 1000f };
    var states = new List<(string Caption, BrakeMeterState? State)>();
    var trainer = new BrakeTrainer();
    BrakeMeterState? At(float d, float speed, float brake, float now) => trainer.Follow(new[] { trace }, map, d, speed, brake, now);
    states.Add(("Approach: the peak to come (outline)", At(70f, 60f, 0f, 0f)));
    states.Add(("Brake point, 80% asked: in the green", At(108f, 55f, 0.79f, 0.1f)));
    states.Add(("Brake point, 55%: too soft", At(110f, 55f, 0.55f, 0.15f)));
    states.Add(("Bleeding off, on 45%: in the green, arrow down", At(142f, 45f, 0.47f, 0.4f)));
    states.Add(("Bleeding off, still on 80%: release more", At(150f, 45f, 0.80f, 0.45f)));
    // A whole pass for the score: on the target to the bleed-off, then too much brake to the end
    float clock = 1f;
    for (float d = 100f; d <= 184f; d += 2f) At(d, 45f, d < 150f ? trace.TargetAt(d - 100f) : Math.Min(1f, trace.TargetAt(d - 100f) + 0.25f), clock += 0.05f);
    states.Add(("After the release: the score", At(200f, 30f, 0f, clock += 0.05f)));
    Save(Path.Combine(dir, $"brake-meter-states-{lang}.png"), states);

    // A replayed braking zone (corner-coach-sim --brake-trainer <csv>): eight moments of the pass with the most frames
    if (csv != null && File.Exists(csv))
    {
        var rows = File.ReadAllLines(csv).Skip(1).Select(l => l.Split(','))
            .Select(c => (Lap: int.Parse(c[0]), D: float.Parse(c[1]), State: new BrakeMeterState(Enum.Parse<BrakeMeterPhase>(c[2]),
                int.Parse(c[3]), Enum.Parse<BrakeTraceSource>(c[4]), float.Parse(c[5]), float.Parse(c[6]), float.Parse(c[7]),
                float.Parse(c[8]), float.Parse(c[9]), float.Parse(c[10]), float.Parse(c[11]))))
            .ToList();
        // The hardest braking zone (highest target), and of its passes the one of the usual length (not a spin or a crawl)
        var passes = rows.Where(r => r.State.Phase == BrakeMeterPhase.Braking).GroupBy(r => (r.Lap, r.State.Turn)).ToList();
        int hardest = passes.Count == 0 ? -1 : passes.GroupBy(g => g.Key.Turn).OrderByDescending(t => t.Max(g => g.Max(r => r.State.Target))).First().Key;
        var ofTurn = passes.Where(g => g.Key.Turn == hardest && g.Zip(g.Skip(1)).All(x => x.Second.D >= x.First.D)).OrderBy(g => g.Count()).ToList();
        var pass = ofTurn.Count > 0 ? ofTurn[ofTurn.Count / 2] : null;
        if (pass != null)
        {
            var frames = rows.Where(r => r.Lap == pass.Key.Lap && r.State.Turn == pass.Key.Turn).ToList();
            var pick = new List<(string, BrakeMeterState?)>();
            var approachRow = frames.LastOrDefault(r => r.State.Phase == BrakeMeterPhase.Approach);
            if (approachRow.State != null) pick.Add(($"T{pass.Key.Turn} lap {pass.Key.Lap}, {approachRow.D:F0} m: approach", approachRow.State));
            var braking = pass.ToList();
            for (int i = 0; i < 6; i++)
            {
                var row = braking[Math.Min(braking.Count - 1, i * (braking.Count - 1) / 5)];
                pick.Add(($"{row.D:F0} m: braking, target {row.State.Target * 100:F0}%, pedal {row.State.Pressure * 100:F0}%", row.State));
            }
            var resultRow = frames.FirstOrDefault(r => r.State.Phase == BrakeMeterPhase.Result);
            if (resultRow.State != null) pick.Add(($"{resultRow.D:F0} m: result", resultRow.State));
            Save(Path.Combine(dir, $"brake-meter-replay-{lang}.png"), pick);
        }
    }
}

static void Save(string path, List<(string Caption, BrakeMeterState? State)> states)
{
    var panel = new StackPanel { Background = new SolidColorBrush(Color.FromRgb(0x0B, 0x13, 0x2B)) };
    foreach (var (caption, state) in states)
    {
        panel.Children.Add(new TextBlock { Text = caption, Foreground = Brushes.Gray, FontSize = 10, Margin = new Thickness(12, 8, 0, 2) });
        var hud = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE8, 0x10, 0x10, 0x14)), CornerRadius = new CornerRadius(12),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
            Margin = new Thickness(8, 0, 8, 0), Padding = new Thickness(0, 0, 0, 6),
            Child = new BrakeMeterControl { State = state, Height = 16, Margin = new Thickness(12, 6, 12, 0) },
        };
        panel.Children.Add(hud);
    }
    panel.Width = 640;
    panel.Measure(new Size(640, double.PositiveInfinity));
    panel.Arrange(new Rect(panel.DesiredSize));
    panel.UpdateLayout();
    const double scale = 2;
    var bmp = new RenderTargetBitmap((int)(panel.ActualWidth * scale), (int)((panel.ActualHeight + 12) * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
    bmp.Render(panel);
    var enc = new PngBitmapEncoder();
    enc.Frames.Add(BitmapFrame.Create(bmp));
    using var f = File.Create(path);
    enc.Save(f);
    Console.WriteLine($"Picture: {path}");
}

/// <summary>A sound card that reads 40 ms at a time until it is <see cref="Dead"/>, and then still says "playing", as WaveOut does.</summary>
sealed class FakeOutput(int device) : NAudio.Wave.IWavePlayer
{
    private Timer? _timer;
    public int Device => device;
    public volatile bool Dead, Disposed;
    public float Volume { get; set; } = 1f;
    public NAudio.Wave.PlaybackState PlaybackState => NAudio.Wave.PlaybackState.Playing;
    public NAudio.Wave.WaveFormat OutputWaveFormat => new();
    public event EventHandler<NAudio.Wave.StoppedEventArgs>? PlaybackStopped { add { } remove { } }
    public void Init(NAudio.Wave.IWaveProvider source)
    {
        var buffer = new byte[3528];
        _timer = new Timer(_ => { if (!Dead && !Disposed) source.Read(buffer, 0, buffer.Length); }, null, 0, 40);
    }
    public void Play() { }
    public void Pause() { }
    public void Stop() { }
    public void Dispose() { Disposed = true; _timer?.Dispose(); }
}
