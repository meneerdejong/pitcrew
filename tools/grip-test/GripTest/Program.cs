// Grip from the car's own accelerations (26 October 2026): Jack's grip measures per corner pass and what he makes of them
// (grip left at the apex, coasting between brake and turn-in, grip unused on the exit, a tighter line at the same grip), and
// Carlo's stint-against-stint grip comparison with its noise (the laps and what stints change by themselves). Synthetic
// corners and laps, no database, no game.
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.SharedMemory;

int failures = 0;
void Check(string label, bool ok, string detail = "")
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {label}{(ok || detail.Length == 0 ? "" : "  (" + detail + ")")}");
    if (!ok) failures++;
}

// ── One corner on a 3 km lap: braking from 60 m/s at 380 m, apex at 560 m, exit at 620 m, next corner far away ──
var turn = new TrackTurn { Number = 1, SegmentStart = 400, Start = 500, Apex = 560, End = 620, Left = true, AngleDeg = 90, Braked = true };
var next = new TrackTurn { Number = 2, SegmentStart = 1400, Start = 1500, Apex = 1560, End = 1620, Left = false, AngleDeg = 90, Braked = true };
var map = new TrackCornerMap { TrackLength = 3000, Turns = { turn, next } };
var place = CornerMeasure.Place(map, turn, 0);

// The pass: decel 15 m/s² from the brake point; between 480 and the apex the brake bleeds off while the cornering builds
// (or, coasting, the brake is off at 480 and the cornering only starts at 520); on the throttle from the apex.
CornerRun Pass(float apexSpeed, float apexLat, bool coast = false, bool noAccel = false, bool zeros = false, float exitScale = 1f, float brakeAt = 380f)
{
    float from = place.ApproachStart, to = place.SegEnd + 2;
    int count = (int)((to - from) / SessionTrace.Step) + 1;
    var w = new TraceWindow(from, count);
    float time = 0;
    for (int i = 0; i < count; i++)
    {
        float u = w.UAt(i);
        float lat = 0, lon = 0, brake = 0, throttle = 1, steer = 0, speed;
        if (u < brakeAt) speed = 60;
        else if (u < 560)
        {
            // speed falls linearly in distance from 60 to the apex speed
            speed = 60 + (apexSpeed - 60) * (u - brakeAt) / (560f - brakeAt);
            throttle = 0;
            float blendFrom = 480, latFrom = coast ? 520 : 480;
            lon = u < blendFrom ? 15 : coast ? 0 : 15 * (560 - u) / 80f;
            brake = lon > 0.5f ? Math.Max(0.15f, lon / 15f) : 0;
            lat = u < latFrom ? 0 : apexLat * (u - latFrom) / (560 - latFrom);
        }
        else if (u < 660)
        {
            speed = apexSpeed + (u - 560) * 0.15f * exitScale;
            lat = apexLat * (660 - u) / 100f * exitScale;
            lon = -6 * exitScale;
            throttle = 1;
        }
        else { speed = Math.Min(60, apexSpeed + 15 * exitScale + (u - 660) * 0.05f * exitScale); lon = -4; }
        steer = lat / 18f * 0.3f;
        w.Speed[i] = speed; w.Throttle[i] = throttle; w.Brake[i] = brake; w.Steering[i] = steer; w.Gear[i] = 3;
        if (!noAccel) { w.LatAccel[i] = zeros ? 0 : lat; w.LonAccel[i] = zeros ? 0 : lon; }
        w.Time[i] = time;
        time += SessionTrace.Step / speed;
    }
    return CornerMeasure.Measure(w, map, turn, place, 0, "test");
}

bool Near(float v, float target, float tol) => !float.IsNaN(v) && MathF.Abs(v - target) <= tol;

var blend = Pass(25, 18);
Check("peak braking is the 15 m/s² of the pass", Near(blend.PeakDecel, 15, 0.5f), $"{blend.PeakDecel:F2}");
Check("blending brake into the turn keeps the grip up (about 11.5 m/s² at the least)", Near(blend.TransitionGrip, 11.5f, 1.5f), $"{blend.TransitionGrip:F2}");
Check("cornering at the slowest point is the 18 m/s² of the pass", Near(blend.ApexLat, 18, 1.2f), $"{blend.ApexLat:F2}");
Check("the radius at the slowest point is v²/a (about 35 m)", Near(blend.ApexRadius, 25 * 25 / 18f, 3f), $"{blend.ApexRadius:F1}");
Check("the exit uses grip on the throttle", blend.ExitGrip > 8, $"{blend.ExitGrip:F2}");

var coast = Pass(25, 18, coast: true);
Check("coasting between brake and turn-in drops the grip to almost nothing", coast.TransitionGrip < 4, $"{coast.TransitionGrip:F2}");

var none = Pass(25, 18, noAccel: true);
var zero = Pass(25, 18, zeros: true);
Check("a game without accelerations gives no grip measures", float.IsNaN(none.PeakDecel) && float.IsNaN(none.TransitionGrip)
      && float.IsNaN(none.ApexLat) && float.IsNaN(none.ApexRadius) && float.IsNaN(none.ExitGrip));
Check("a game that writes zeros counts as none (AC on some cars)", float.IsNaN(zero.ApexLat) && float.IsNaN(zero.TransitionGrip));

// ── Jack: what the passes say against the best ──
List<CornerFinding> Diagnose(params CornerRun[] recent) => CornerDiagnosis.Diagnose(recent, blend, turn, map);
bool Has(List<CornerFinding> f, FindingKind k) => f.Any(x => x.Kind == k);
int At(List<CornerFinding> f, FindingKind k) => f.FindIndex(x => x.Kind == k);
string Kinds(List<CornerFinding> f) => string.Join(", ", f.Select(x => $"{x.Kind} {x.Value:F0} ({x.Score:F1})"));

var coasting = Diagnose(coast, coast, coast);
var entry = coasting.FirstOrDefault(x => x.Kind == FindingKind.GripUnusedEntry);
Check("coasting into the corner is GripUnusedEntry, most of the grip gone", entry != null && entry.Value > 60, Kinds(coasting));

var timid = Pass(23, 16);
var timidFindings = Diagnose(timid, timid, timid);
Check("a slower apex with less cornering is grip left at the apex", Has(timidFindings, FindingKind.GripLeftApex)
      && !Has(timidFindings, FindingKind.LineTight), Kinds(timidFindings));
Check("the grip finding comes right after the slower apex it explains",
      At(timidFindings, FindingKind.ApexSlow) >= 0 && At(timidFindings, FindingKind.GripLeftApex) == At(timidFindings, FindingKind.ApexSlow) + 1,
      Kinds(timidFindings));
var apexSlow = timidFindings.First(x => x.Kind == FindingKind.ApexSlow);
Check("Jack's why after 'slower at the apex' is the grip left", CornerCoach.GripWhy(apexSlow, timidFindings)?.Kind == FindingKind.GripLeftApex);
Check("the grip left is said in percent", CornerCoach.DiagnosisArgs(timidFindings.First(x => x.Kind == FindingKind.GripLeftApex)) is [Percent p] && p.Value is > 8 and < 15);

var tight = Pass(21, 18);
var tightFindings = Diagnose(tight, tight, tight);
Check("a slower apex at the same grip is a tighter line, not grip left", Has(tightFindings, FindingKind.LineTight)
      && !Has(tightFindings, FindingKind.GripLeftApex), Kinds(tightFindings));
var line = tightFindings.FirstOrDefault(x => x.Kind == FindingKind.LineTight);
Check("the tighter line is said in metres of radius", line != null && CornerCoach.DiagnosisArgs(line) is [Meters m] && m.Value > 8, Kinds(tightFindings));

var lazyExit = Pass(25, 18, exitScale: 0.8f);
var exitFindings = Diagnose(lazyExit, lazyExit, lazyExit);
Check("a softer exit is grip unused on the exit", Has(exitFindings, FindingKind.GripUnusedExit), Kinds(exitFindings));

var same = Diagnose(Pass(25, 18), Pass(25, 18), Pass(25, 18));
Check("the same pass again has no grip findings", !same.Any(x => x.Kind is FindingKind.GripLeftApex or FindingKind.GripUnusedEntry
      or FindingKind.GripUnusedExit or FindingKind.LineTight), Kinds(same));
var blind = Diagnose(Pass(23, 16, noAccel: true), Pass(23, 16, noAccel: true), Pass(23, 16, noAccel: true));
Check("without accelerations Jack names the slower apex but no grip", Has(blind, FindingKind.ApexSlow)
      && !blind.Any(x => x.Kind is FindingKind.GripLeftApex or FindingKind.LineTight), Kinds(blind));
Check("the grip findings sit on the skill ladder", SkillLadder.RungOf(FindingKind.GripLeftApex) == SkillRung.Rotation
      && SkillLadder.RungOf(FindingKind.GripUnusedEntry) == SkillRung.TrailBraking && SkillLadder.RungOf(FindingKind.LineTight) == SkillRung.Line);
Check("corner time splits into entry and corner-exit phases",
      blend.EntryTime > 0 && blend.CornerExitTime > 0 && Near(blend.EntryTime + blend.CornerExitTime, blend.CornerTime, 0.001f),
      $"{blend.EntryTime:F3} + {blend.CornerExitTime:F3} vs {blend.CornerTime:F3}");
var latePinchedExit = Pass(25, 18, exitScale: 0.7f, brakeAt: 396f);
var latePinchedFindings = Diagnose(latePinchedExit, latePinchedExit, latePinchedExit);
Check("late braking that keeps apex speed but hurts the exit and straight is diagnosed as BrakeLate",
      latePinchedExit.StraightLoss(blend) >= 0.06f && Has(latePinchedFindings, FindingKind.BrakeLate),
      $"straightLoss={latePinchedExit.StraightLoss(blend):F3}, {Kinds(latePinchedFindings)}");

// ── Carlo: a stint against the stint before ──
var rng = new Random(7);
GripEnvelope Stint(int laps, float medium, float fast, float braking, float noise)
{
    var e = new GripEnvelope();
    for (int lap = 1; lap <= laps + 1; lap++)   // the last lap stays open, like the lap the driver is on
    {
        float k = 1 + noise * (float)(rng.NextDouble() * 2 - 1);
        for (int i = 0; i < 200; i++)
        {
            float f = 0.6f + 0.4f * i / 199f;   // a spread of cornering up to the lap's limit
            e.Add(lap, 130 / 3.6f, medium * k * f, 0, 0);
            e.Add(lap, 200 / 3.6f, -fast * k * f, 0, 0);
            e.Add(lap, 150 / 3.6f, 1, braking * k * f, 0.8f);
        }
    }
    return e;
}

var a = Stint(6, 18, 17, 15, 0.005f);
Check("a stint counts its finished laps, not the one in progress", a.Laps(GripBand.Medium) == 6 && a.Laps(GripBand.Slow) == 0);
Check("cornering either way counts (the sign of the lateral force)", a.Laps(GripBand.Fast) == 6 && Near(a.Value(GripBand.Fast), 17 * 0.96f, 0.4f),
      $"{a.Value(GripBand.Fast):F2}");
var more = Stint(6, 18 * 1.05f, 17, 15, 0.005f);
var shifts = GripEnvelope.Compare(a, more, out float quiet);
Check("five percent more grip in the medium corners is named", shifts.Count == 1 && shifts[0].Band == GripBand.Medium && shifts[0].Percent is > 4 and < 6,
      string.Join(", ", shifts.Select(x => $"{x.Band} {x.Percent:F1}%")));
Check("quiet laps: the noise is what the grip moves between stints by itself",
      shifts.Count == 1 && Near(shifts[0].Noise, GripEnvelope.StintFloor(GripBand.Medium), 0.3f) && Near(quiet, GripEnvelope.StintFloor(GripBand.Braking), 0.3f),
      $"{quiet:F2}");
var little = GripEnvelope.Compare(a, Stint(6, 18 * 1.03f, 17, 15, 0.005f), out _);
Check("three percent is not named, however quiet the laps (stints move that much by themselves)", little.Count == 0,
      string.Join(", ", little.Select(x => $"{x.Band} {x.Percent:F1}%")));
var sameStint = GripEnvelope.Compare(a, Stint(6, 18, 17, 15, 0.005f), out _);
Check("the same car again: no difference", sameStint.Count == 0, string.Join(", ", sameStint.Select(x => $"{x.Band} {x.Percent:F1}%")));
var noisyA = Stint(6, 18, 17, 15, 0.08f);
var noisyB = Stint(6, 18 * 1.04f, 17, 15, 0.08f);
var noisy = GripEnvelope.Compare(noisyA, noisyB, out float loud);
Check("four percent in stints that move eight percent a lap is not named", noisy.All(x => x.Band != GripBand.Medium), $"noise {loud:F1}");
Check("noisy laps add their own noise to the stint floor", loud > GripEnvelope.StintFloor(GripBand.Braking) + 1f, $"{loud:F2}");
var brakes = Stint(6, 18, 17, 15 * 1.1f, 0.005f);
Check("braking is left out when asked (advice that did not touch the brakes)",
      GripEnvelope.Compare(a, brakes, out _, new[] { GripBand.Slow, GripBand.Medium, GripBand.Fast }).Count == 0
      && GripEnvelope.Compare(a, brakes, out _).Any(x => x.Band == GripBand.Braking));
Check("too few laps: nothing to compare", GripEnvelope.Compare(Stint(3, 18, 17, 15, 0.005f), more, out float nan).Count == 0 && float.IsNaN(nan));

// ── What a game gives per wheel: the GripChannels line in sync.log ──
var probe = new GripChannels();
TelemetryData Frame(float lat, float steer, float[]? slip, float[]? load, float[]? camber) => new()
{
    GameState = GameState.IngamePlaying, Speed = 40, CarName = "GT3", TrackName = "Zandvoort", Steering = steer,
    LocalAcceleration = new[] { lat, 0f, 0f }, TyreSlipAngle = slip, TyreLoad = load, TyreCamber = camber,
};
for (int i = 0; i < 200; i++) probe.Add("ACC", Frame(0.2f, 0f, new[] { 0.1f, 0.1f, 0.1f, 0.1f }, new float[4], null));
for (int i = 0; i < GripChannels.CorneringFrames - 1; i++)
    probe.Add("ACC", Frame(i % 2 == 0 ? 12f : -12f, 0.2f, new[] { 4f, -4f, 3f, -3f }, new float[4], null));
Check("no note before enough hard cornering", probe.Note == null);
probe.Add("ACC", Frame(12f, 0.2f, new[] { 4f, -4f, 3f, -3f }, new float[4], null));
string note = probe.Note ?? "";
Console.WriteLine("      " + note);
Check("the note says the slip angle is given, with its size in the corners", note.Contains("slip angle straight") && note.Contains("FL 4.0/4.0"), note);
Check("the note says a channel of zeros is not filled", note.Contains("load all zeros"), note);
Check("the note lists in one go what the reader does not read for this game",
      note.EndsWith("not read: camber, aligning torque, steering torque, slip speed, grip, lateral stiffness"), note);
var ams2Probe = new GripChannels();
for (int i = 0; i < GripChannels.CorneringFrames; i++)
{
    var f = Frame(i % 2 == 0 ? 12f : -12f, 0.2f, null, null, null);
    f.TyreSlipSpeed = new float[4]; f.TyreGrip = new float[4]; f.TyreLateralStiffness = new float[4];
    ams2Probe.Add("Automobilista 2", f);
}
Check("AMS2's three obsolete fields show as zeros when it no longer fills them", ams2Probe.Note?.StartsWith(
      "Automobilista 2 / GT3: slip speed all zeros (not filled by the game); grip all zeros (not filled by the game); lateral stiffness all zeros") == true,
      ams2Probe.Note ?? "no note");
var lmuProbe = new GripChannels();
for (int i = 0; i < GripChannels.CorneringFrames; i++)
{
    var f = Frame(i % 2 == 0 ? 12f : -12f, 0.2f, null, null, null);
    f.SteeringShaftTorque = i % 2 == 0 ? 9f : -9f;
    lmuProbe.Add("LMU", f);
}
Check("the steering shaft torque is described by its size in the corners", lmuProbe.Note?.Contains("steering torque straight - Nm, corners 9.0/9.0 Nm") == true,
      lmuProbe.Note ?? "no note");
probe.Add("ACC", new TelemetryData { GameState = GameState.IngamePlaying, Speed = 40, CarName = "GT3", TrackName = "Spa", LocalAcceleration = new[] { 12f, 0f, 0f } });
Check("another track starts a new note", probe.Note == null);

// ── Carlo's tyres per wheel over a stint ──
var tyres = new TyreGripStats();
for (int i = 0; i < 100; i++)
{
    // straight: static camber; right-hand corner (load on the left) and left-hand corner (load on the right)
    tyres.Add(new[] { 0f, 0f, 0f, 0f }, new[] { 4000f, 4000f, 4500f, 4500f }, new[] { -3.5f, -3.4f, -2.2f, -2.1f }, 0.3f, 0f, 1f, 0f, 0.05f);
    tyres.Add(new[] { 5f, 5f, 3f, 3f }, new[] { 7000f, 1500f, 7500f, 2000f }, new[] { -0.8f, -5.5f, -0.5f, -4f }, 14f, 0.2f, 0.4f, 0f, 0.05f);
    tyres.Add(new[] { -5f, -5f, -3f, -3f }, new[] { 1500f, 7000f, 2000f, 7500f }, new[] { -5.5f, -0.8f, -4f, -0.5f }, -14f, -0.2f, 0.4f, 0f, 0.05f);
}
Check("camber on the straight per wheel", Near(tyres.StraightCamber(0), -3.5f, 0.01f) && Near(tyres.StraightCamber(3), -2.1f, 0.01f));
Check("camber in the corners on the loaded (outside) wheel of each axle, whichever side the corner goes",
      Near(tyres.LoadedCamber(0), -0.8f, 0.01f) && Near(tyres.LoadedCamber(1), -0.5f, 0.01f), tyres.Describe());
Check("slip angle size per axle in mid-corner: front over rear is understeer", Near(tyres.MidCornerSlip(0), 5f, 0.01f) && Near(tyres.MidCornerSlip(1), 3f, 0.01f));
var none2 = new TyreGripStats();
none2.Add(null, null, null, 14f, 0.2f, 0.4f, 0f, 0.05f);
Check("a game without the channels leaves Carlo's log line out", !none2.HasAny && none2.Describe() == "");

Console.WriteLine(failures == 0 ? "All grip checks passed." : $"{failures} grip check(s) failed.");
return failures == 0 ? 0 : 1;
