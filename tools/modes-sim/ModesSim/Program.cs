// Simulatietest van de destructie-modus, de rally-modus en de pakketten van BeamNG (PCB3),
// DiRT Rally 2.0 en Richard Burns Rally. Synthetische ritten met een verwachte uitkomst volgens
// de regels in DestructionScorer en RallyStageTracker.
using System.Numerics;
using System.Text;
using PitCrewSharp.Core.Destruction;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Rally;
using PitCrewSharp.Core.SharedMemory;

var failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "OK   " : "FAIL ") + what);
    if (!ok) failures++;
}

// ═══ destructie ═══════════════════════════════════════════════════════════
// Een monstertruck op 60 Hz, zoals de BeamNG-koppeling stuurt. Hoeken in graden: yaw om de
// hoogteas, pitch om de dwarsas (+ = neus omhoog), roll om de lengteas.
Console.WriteLine("── destructie");

(DestructionScorer Scorer, List<StuntEvent> Events, Truck Truck) NewTruck()
{
    var scorer = new DestructionScorer();
    var events = new List<StuntEvent>();
    scorer.Event += (_, e) => events.Add(e);
    return (scorer, events, new Truck(scorer));
}
int Count(List<StuntEvent> ev, StuntEventKind kind) => ev.Count(e => e.Kind == kind);

// 1. Rechtdoor rijden: niets.
{
    var (s, ev, t) = NewTruck();
    t.Drive(5, 15);
    s.Finish();
    Check(ev.Count == 0 && s.Stats.TotalPoints == 0, "rechtdoor rijden: geen punten, geen gebeurtenissen");
}

// 2. Een sprong van ~1,6 s, recht geland: punten voor lucht, hoogte en afstand; combo na 3 s bijgeschreven.
{
    var (s, ev, t) = NewTruck();
    t.Drive(1, 15);
    var (air, height, distance) = t.Jump(8f);
    t.Drive(4, 15);
    float expected = DestructionScorer.AirPointsPerSecond * air + DestructionScorer.HeightPointsPerMeter * height
                     + DestructionScorer.DistancePointsPerMeter * distance;
    var jump = ev.FirstOrDefault(e => e.Kind is StuntEventKind.BigAir or StuntEventKind.Jump);
    Check(s.Stats.Jumps == 1 && Count(ev, StuntEventKind.BigAir) == 1, $"sprong van {air:F2} s (hoog {height:F1} m) is big air");
    Check(MathF.Abs(jump.Points - expected) < expected * 0.08f, $"punten ≈ {expected:F0}: {jump.Points:F0}");
    Check(Count(ev, StuntEventKind.ComboBanked) == 1 && MathF.Abs(s.Stats.StylePoints - jump.Points) < 1f,
        "na 3 s stilte is de combo bijgeschreven");
}

// 3. Backflip: 360° achterover in de lucht, recht op de wielen.
{
    var (s, ev, t) = NewTruck();
    t.Drive(1, 15);
    t.Jump(9f, pitchDeg: 360f);
    t.Drive(4, 15);
    Check(Count(ev, StuntEventKind.Backflip) == 1 && s.Stats.Backflips == 1, $"backflip herkend (flips: {s.Stats.Backflips})");
    Check(s.Stats.StylePoints > DestructionScorer.BackflipPoints, $"backflip levert veel op: {s.Stats.StylePoints:F0}");
}

// 4. Frontflip, en een flip van 320° telt ook (niemand landt op precies 360).
{
    var (s, ev, t) = NewTruck();
    t.Drive(1, 15);
    t.Jump(9f, pitchDeg: -320f);
    t.Drive(4, 15);
    Check(Count(ev, StuntEventKind.Frontflip) == 1 && s.Stats.Frontflips == 1, "frontflip van 320° telt");
}

// 5. Barrel roll.
{
    var (s, ev, t) = NewTruck();
    t.Drive(1, 15);
    t.Jump(9f, rollDeg: 360f);
    t.Drive(4, 15);
    Check(Count(ev, StuntEventKind.BarrelRoll) == 1 && s.Stats.BarrelRolls == 1, "barrel roll herkend");
}

// 6. Halve flip, op het dak: crash-landing, geen sprongpunten; blijft liggen = over de kop.
{
    var (s, ev, t) = NewTruck();
    t.Drive(1, 15);
    t.Jump(8f, pitchDeg: 180f, landOnRoof: true);
    t.Drive(3, 0, contact: 0);
    Check(Count(ev, StuntEventKind.CrashLanding) == 1 && s.Stats.Jumps == 0, "op het dak: crash-landing, geen sprong");
    Check(s.Stats.Rollovers == 1 && s.Stats.DestructionPoints >= DestructionScorer.RolloverPoints, "blijft liggen: over de kop, sloop-punten");
    Check(s.Stats.StylePoints == 0, "geen stijlpunten voor een mislukte flip");
}

// 7. Een truck die op zijn dak ligt (geen wielcontact, geen vrije val) springt niet.
{
    var (s, ev, t) = NewTruck();
    t.Pitch = 180f;
    t.Drive(4, 0, contact: 0);
    Check(s.Stats.Jumps == 0 && Count(ev, StuntEventKind.CrashLanding) == 0, "op het dak liggen is geen sprong");
}

// 8. Wheelie van 2 s: punten per seconde; een wheelie van 0,4 s telt niet.
{
    var (s, ev, t) = NewTruck();
    t.Drive(1, 6);
    t.Drive(2, 6, contact: StuntFrame.RearLeft | StuntFrame.RearRight);
    t.Drive(1, 6);
    t.Drive(0.4f, 6, contact: StuntFrame.RearLeft | StuntFrame.RearRight);
    t.Drive(4, 6);
    var w = ev.Where(e => e.Kind == StuntEventKind.Wheelie).ToList();
    Check(w.Count == 1 && MathF.Abs(w[0].Value - 2f) < 0.1f, $"één wheelie van 2 s (telt {w.Count}, {(w.Count > 0 ? w[0].Value : 0):F2} s)");
    Check(w.Count == 1 && MathF.Abs(w[0].Points - 2f * DestructionScorer.WheeliePointsPerSecond) < 40f, "wheelie: 250 punten per seconde");
}

// 9. Nose wheelie en op twee wielen aan één kant.
{
    var (s, ev, t) = NewTruck();
    t.Drive(1, 6);
    t.Drive(1.5f, 6, contact: StuntFrame.FrontLeft | StuntFrame.FrontRight);
    t.Drive(4, 6);
    t.Drive(1.5f, 8, contact: StuntFrame.FrontLeft | StuntFrame.RearLeft, rollDeg: 40f);
    t.Drive(4, 8);
    Check(Count(ev, StuntEventKind.NoseWheelie) == 1 && Count(ev, StuntEventKind.TwoWheels) == 1, "nose wheelie en twee wielen herkend");
}

// 10. Donuts: 200°/s gedurende 4 s = 800° = twee donuts.
{
    var (s, ev, t) = NewTruck();
    t.Drive(1, 3);
    t.Drive(4, 3, yawRateDeg: 200f);
    t.Drive(4, 3);
    Check(s.Stats.Donuts == 2 && Count(ev, StuntEventKind.Donut) == 2, $"twee donuts (telt {s.Stats.Donuts})");
}

// 11. Combo: wheelie en binnen 3 s een sprong: de sprong telt ×1,5, één combo.
{
    var (s, ev, t) = NewTruck();
    t.Drive(1, 8);
    t.Drive(1.5f, 8, contact: StuntFrame.RearLeft | StuntFrame.RearRight);
    t.Drive(1, 12);
    t.Jump(7f);
    t.Drive(4, 12);
    var jump = ev.First(e => e.Kind is StuntEventKind.Jump or StuntEventKind.BigAir);
    Check(jump.Multiplier == 1.5f, $"tweede stunt telt ×1,5 (×{jump.Multiplier})");
    Check(Count(ev, StuntEventKind.ComboBanked) == 1 && ev.First(e => e.Kind == StuntEventKind.ComboBanked).Value == 2,
        "één combo met twee stunts");
}

// 12. Bijna om (70° op twee wielen) en weer rechtop: een save.
{
    var (s, ev, t) = NewTruck();
    t.Drive(1, 8);
    t.Drive(0.8f, 8, contact: StuntFrame.FrontLeft | StuntFrame.RearLeft, rollDeg: 70f);
    t.Drive(4, 8);
    Check(s.Stats.Saves == 1 && Count(ev, StuntEventKind.Save) == 1, "save herkend");
}

// 13. Scheef neergekomen (60° op de wielen) en gered: de sprong telt alsnog, plus een save.
{
    var (s, ev, t) = NewTruck();
    t.Drive(1, 15);
    t.Jump(8f, rollDeg: 65f, landCrooked: true);
    t.Drive(1, 15);
    t.Drive(4, 15);
    Check(s.Stats.Jumps == 1 && s.Stats.Saves == 1 && Count(ev, StuntEventKind.CrashLanding) == 0,
        $"scheve landing gered: sprong + save (sprongen {s.Stats.Jumps}, saves {s.Stats.Saves})");
}

// 14. Over de kop tijdens een combo: combo kwijt.
{
    var (s, ev, t) = NewTruck();
    t.Drive(1, 8);
    t.Drive(1.5f, 8, contact: StuntFrame.RearLeft | StuntFrame.RearRight);
    t.Drive(0.5f, 8);
    t.Roll = 120f;
    t.Drive(2, 0, contact: 0);
    Check(Count(ev, StuntEventKind.ComboLost) == 1 && s.Stats.StylePoints == 0 && s.Stats.StylePointsLost > 0,
        "over de kop: combo kwijt");
}

// 15. Sloop: 20% kapot = 2000 punten, twee delen eraf = 800; na een reset geen min.
{
    var (s, ev, t) = NewTruck();
    t.Drive(1, 10);
    t.Damage = new VehicleDamage(0.2f, 5, 2, "Hood Panel", 0.1f, 1, 0, 0);
    t.Drive(0.5f, 10);
    Check(MathF.Abs(s.Stats.DestructionPoints - 2800f) < 1f, $"sloop: 2000 + 2 × 400 = {s.Stats.DestructionPoints:F0}");
    var part = ev.First(e => e.Kind == StuntEventKind.PartLost);
    Check(part.Value == 2 && part.Text == "Hood Panel", "verloren delen gemeld met naam");
    t.Damage = VehicleDamage.None;
    t.ResetVehicle();
    t.Drive(1, 10);
    Check(MathF.Abs(s.Stats.DestructionPoints - 2800f) < 1f && MathF.Abs(s.DestructionMeter) < 0.001f, "na een reset: meter op nul, punten blijven");
}

// 16. Een auto platrijden: klap met een voertuig ernaast; niet twee keer binnen een seconde.
{
    var (s, ev, t) = NewTruck();
    t.Drive(1, 8);
    t.OtherGap = 0.8f;
    t.Collision = 800f;
    t.Drive(0.1f, 8);
    t.Drive(0.3f, 8);
    t.Collision = 0f;
    t.OtherGap = float.NaN;
    t.Drive(1, 8);
    Check(s.Stats.Crushes == 1 && Count(ev, StuntEventKind.Crush) == 1, $"één crush (telt {s.Stats.Crushes})");
}

// 16b. Met PCB6 telt wat je anderen aandoet: punten naar hun schade, een melding per aanrijding, total loss extra.
//      Platrijden op afstand (16) staat dan uit: de echte schade bij de ander is bekend.
{
    var (s, ev, t) = NewTruck();
    t.Dealt = 0f;
    t.Drive(1, 8);
    // Een aanrijding: in 0,3 s 4000 schade bij de ander, met een auto vlak naast ons en een klap in onze truck.
    t.OtherGap = 0.8f;
    t.Collision = 800f;
    for (int i = 1; i <= 6; i++) { t.Dealt = i * 4000f / 6; t.Drive(0.05f, 8); }
    t.Collision = 0f;
    t.OtherGap = float.NaN;
    t.Drive(0.3f, 8);
    Check(Count(ev, StuntEventKind.Crush) == 0, "aanrijding loopt nog: nog geen melding");
    t.Drive(0.5f, 8);
    var hit = ev.FirstOrDefault(e => e.Kind == StuntEventKind.Crush);
    Check(Count(ev, StuntEventKind.Crush) == 1 && MathF.Abs(hit.Value - 4000f) < 1f && MathF.Abs(hit.Points - 800f) < 1f,
        $"één melding na de aanrijding: schade {hit.Value:F0}, {hit.Points:F0} punten (4000 × 0,2)");
    Check(MathF.Abs(s.Stats.DestructionPoints - 800f) < 1f && MathF.Abs(s.Stats.DamageDealt - 4000f) < 1f,
        $"sloop telt de schade bij de ander, niet de klap op afstand: {s.Stats.DestructionPoints:F0}");

    // Een kleine tik (500): punten, geen melding.
    t.Dealt += 500f;
    t.Drive(1, 8);
    Check(Count(ev, StuntEventKind.Crush) == 1 && MathF.Abs(s.Stats.DestructionPoints - 900f) < 1f, "kleine tik: 100 punten, geen melding");

    // Total loss: 12.000 erbij en de teller op 1. Eén melding (Wreck), geen Crush ernaast.
    t.Dealt += 6000f; t.Drive(0.05f, 8);
    t.Dealt += 6000f; t.Wrecked = 1; t.Drive(0.05f, 8);
    t.Drive(1, 8);
    var wreck = ev.FirstOrDefault(e => e.Kind == StuntEventKind.Wreck);
    Check(Count(ev, StuntEventKind.Wreck) == 1 && Count(ev, StuntEventKind.Crush) == 1
          && MathF.Abs(wreck.Points - (12000f * 0.2f + 1500f)) < 1f && s.Stats.CarsWrecked == 1,
        $"total loss: één melding, {wreck.Points:F0} punten (2400 + 1500)");

    // De mod opnieuw geladen (teller terug naar 0): geen minpunten, daarna telt het gewoon door.
    float before = s.Stats.DestructionPoints;
    t.Dealt = 0f; t.Wrecked = 0;
    t.Drive(0.5f, 8);
    Check(MathF.Abs(s.Stats.DestructionPoints - before) < 1f, "teller opnieuw begonnen: geen minpunten");
    t.Dealt = 2000f;
    t.Drive(0.05f, 8);
    var stats = s.Finish();
    Check(Count(ev, StuntEventKind.Crush) == 2 && MathF.Abs(stats.DestructionPoints - (before + 400f)) < 1f,
        "een aanrijding die nog liep wordt bij het afsluiten gemeld");
    Check(stats.Crushes == 3 && s.DamageDealtKnown, $"drie aanrijdingen geteld ({stats.Crushes})");
}

// 17. Hetzelfde pakket twee keer telt niet dubbel.
{
    var (s, ev, t) = NewTruck();
    t.Drive(1, 6);
    t.Drive(2, 6, contact: StuntFrame.RearLeft | StuntFrame.RearRight, duplicateFrames: true);
    t.Drive(4, 6);
    var w = ev.FirstOrDefault(e => e.Kind == StuntEventKind.Wheelie);
    Check(MathF.Abs(w.Value - 2f) < 0.1f, $"dubbele pakketten: wheelie blijft 2 s ({w.Value:F2})");
}

// 18. De draaiing uit de oriëntatie klopt ook voor grote stappen.
{
    var rot = DestructionScorer.RotationDeg(Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ,
        Truck.Rotate(Vector3.UnitX, 0, 90, 0), Truck.Rotate(Vector3.UnitY, 0, 90, 0), Truck.Rotate(Vector3.UnitZ, 0, 90, 0));
    Check(MathF.Abs(rot.X - 90f) < 0.01f && MathF.Abs(rot.Y) < 0.01f && MathF.Abs(rot.Z) < 0.01f,
        $"90° om de dwarsas in één stap: ({rot.X:F2}, {rot.Y:F2}, {rot.Z:F2})");
}

// ═══ rally ════════════════════════════════════════════════════════════════
Console.WriteLine("── rally");
const float RDt = 0.05f;

(RallyStageTracker Tracker, List<RallyEvent> Events) NewStage()
{
    var tracker = new RallyStageTracker();
    var events = new List<RallyEvent>();
    tracker.Event += (_, e) => events.Add(e);
    return (tracker, events);
}
void SelfTimed(RallyStageTracker tr, float seconds, float kmh, float collision = 0,
               CarCondition cond = CarCondition.Good)
{
    for (float t = 0; t < seconds; t += RDt)
        tr.Update(new RallyFrame(RDt, kmh, float.NaN, float.NaN, float.NaN, false, float.NaN, collision, cond, ConditionArea.None));
}

// 19. BeamNG (zelf timen): 3 s stil, 125 s op 60 km/h (2083 m), 7 s stil: één proef van ~125 s.
{
    var (tr, ev) = NewStage();
    SelfTimed(tr, 3, 0);
    SelfTimed(tr, 125, 60);
    SelfTimed(tr, 7, 0);
    Check(tr.Phase == RallyStageTracker.State.Finished && ev.Count(e => e.Kind == RallyEventKind.StageFinished) == 1, "proef uitgereden");
    Check(MathF.Abs(tr.Stats.Time - 125f) < 0.2f && MathF.Abs(tr.Stats.Distance - 2083f) < 5f,
        $"tijd {tr.Stats.Time:F1} s, afstand {tr.Stats.Distance:F0} m (de stilstand telt niet mee)");
    Check(tr.Stats.Splits.Length == 2 && MathF.Abs(tr.Stats.Splits[0] - 60f) < 0.2f, $"tussentijden per km: {string.Join(", ", tr.Stats.Splits.Select(s => s.ToString("F1")))}");
    Check(MathF.Abs(tr.Stats.AverageSpeedKmh - 60f) < 0.5f, $"gemiddeld {tr.Stats.AverageSpeedKmh:F1} km/h");
}

// 20. Even rijden (100 m) en stilstaan is geen proef.
{
    var (tr, ev) = NewStage();
    SelfTimed(tr, 6, 60);
    SelfTimed(tr, 8, 0);
    Check(tr.Phase == RallyStageTracker.State.Waiting && ev.Count(e => e.Kind == RallyEventKind.StageFinished) == 0, "100 m is geen proef");
}

// 21. De game timet (DR2/RBR): tussentijden, eindtijd van de game, en een tweede run tegen de eerste.
RallyReference? reference = null;
foreach (float pace in new[] { 1.0f, 0.95f })
{
    var (tr, ev) = NewStage();
    tr.Event += (_, e) => { if (e.Kind == RallyEventKind.StageStarted) tr.Reference = reference; };
    const float length = 3000f;
    for (float t = 0; t < 2; t += RDt)
        tr.Update(new RallyFrame(RDt, 0, 0, -5, length, false, float.NaN, 0, CarCondition.Good, ConditionArea.None));
    float stageTime = 100f * pace;
    for (float t = 0; t < stageTime; t += RDt)
        tr.Update(new RallyFrame(RDt, 108, t, t / stageTime * length, length, false, float.NaN, 0, CarCondition.Good, ConditionArea.None));
    tr.Update(new RallyFrame(RDt, 50, stageTime + 0.05f, length, length, true, stageTime, 0, CarCondition.Good, ConditionArea.None));
    Check(tr.Phase == RallyStageTracker.State.Finished && MathF.Abs(tr.Stats.Time - stageTime) < 0.01f,
        $"eindtijd van de game: {tr.Stats.Time:F2} s");
    Check(tr.Stats.Splits.Length == 2, $"tussentijden bij 1 en 2 km, niet bij de finish ({tr.Stats.Splits.Length})");
    if (reference != null)
    {
        var split = ev.First(e => e.Kind == RallyEventKind.Split);
        Check(split.Delta < -1f && tr.Stats.DeltaToBest < -4f, $"sneller dan de vorige: split {split.Delta:F2} s, eind {tr.Stats.DeltaToBest:F2} s");
    }
    reference = new RallyReference(tr.Stats.Splits, tr.Stats.Time, length);
}

// 22. Opnieuw gestart halverwege: de oude proef vervalt, een nieuwe begint.
{
    var (tr, ev) = NewStage();
    for (float t = 0; t < 30; t += RDt)
        tr.Update(new RallyFrame(RDt, 100, t + 0.1f, t * 25, 3000, false, float.NaN, 0, CarCondition.Good, ConditionArea.None));
    for (float t = 0; t < 5; t += RDt)
        tr.Update(new RallyFrame(RDt, 50, t + 0.1f, t * 10, 3000, false, float.NaN, 0, CarCondition.Good, ConditionArea.None));
    Check(ev.Count(e => e.Kind == RallyEventKind.StageAbandoned) == 1 && ev.Count(e => e.Kind == RallyEventKind.StageStarted) == 2
          && tr.Time < 6f, $"herstart: nieuwe proef ({tr.Time:F1} s)");
    Check(tr.Stats.Hits == 0 && ev.Count(e => e.Kind == RallyEventKind.Hit) == 0, "de snelheidsval van de herstart is geen klap");
}

// 23. Klappen en de staat van de auto.
{
    var (tr, ev) = NewStage();
    SelfTimed(tr, 10, 50);
    SelfTimed(tr, 0.05f, 50, collision: 900);
    SelfTimed(tr, 5, 50, collision: 900, cond: CarCondition.Critical);
    Check(tr.Stats.Hits == 1 && ev.Count(e => e.Kind == RallyEventKind.Hit) == 1, "één klap geteld");
    Check(tr.Condition == CarCondition.Critical && ev.Count(e => e.Kind == RallyEventKind.ConditionWorse) == 1, "auto kritiek gemeld");
    var t = new TelemetryData();
    t.SuspensionDamage[2] = 0.6f;
    Check(RallyStageTracker.ConditionOf(t, null) == (CarCondition.Critical, ConditionArea.Suspension), "ophanging 60% kapot: kritiek");
    Check(RallyStageTracker.ConditionOf(new TelemetryData(), new VehicleDamage(0.02f, 1, 0, "", 0, 0, 0, 1))
          == (CarCondition.Critical, ConditionArea.Tyre), "lekke band: kritiek");
    Check(RallyStageTracker.ConditionOf(new TelemetryData(), null) == (CarCondition.Good, ConditionArea.None), "niets: goed");
}

// 23b. DR2/RBR melden geen botsingen: een klap uit de vertraging (100 -> 40 in één frame), remmen niet.
{
    var (tr, ev) = NewStage();
    float t = 0.1f, d = 0f;
    void Frame(float kmh)
    {
        tr.Update(new RallyFrame(RDt, kmh, t, d, 5000, false, float.NaN, 0, CarCondition.Good, ConditionArea.None));
        t += RDt;
        d += kmh / 3.6f * RDt;
    }
    for (int i = 0; i < 100; i++) Frame(100);
    for (int i = 0; i < 60; i++) Frame(100 - i * 100f / 60f);   // 3 s remmen tot stilstand: ~9 m/s²
    Check(tr.Stats.Hits == 0, $"hard remmen is geen klap ({tr.Stats.Hits})");
    for (int i = 0; i < 100; i++) Frame(MathF.Min(100, i * 2));
    Frame(40);
    for (int i = 0; i < 20; i++) Frame(40);
    Check(tr.Stats.Hits == 1 && ev.Count(e => e.Kind == RallyEventKind.Hit) == 1, $"100 -> 40 in één frame is een klap ({tr.Stats.Hits})");
}

// 23c. Halverwege erbij (app later gestart): km 1 en 2 zonder tussentijd, de rest wel, en niet compleet.
{
    var (tr, ev) = NewStage();
    const float length = 5000f;
    for (float t = 150; t < 250; t += RDt)
        tr.Update(new RallyFrame(RDt, 90, t, 2500 + (t - 150) * 25, length, false, float.NaN, 0, CarCondition.Good, ConditionArea.None));
    tr.Update(new RallyFrame(RDt, 50, 250.05f, length, length, true, 250f, 0, CarCondition.Good, ConditionArea.None));
    var s = tr.Stats;
    Check(tr.Phase == RallyStageTracker.State.Finished && !s.Complete && MathF.Abs(s.Time - 250f) < 0.01f,
        $"uitgereden, eindtijd klopt, niet compleet (compleet={s.Complete})");
    Check(s.Splits.Length == 4 && float.IsNaN(s.Splits[0]) && float.IsNaN(s.Splits[1]) && MathF.Abs(s.Splits[2] - 170f) < 0.1f,
        $"tussentijden: {string.Join(", ", s.Splits.Select(x => x.ToString("F1")))}");
    Check(ev.Count(e => e.Kind == RallyEventKind.Split) == 2, "alleen km 3 en 4 gemeld");
}

// 23d. DiRT Rally 2.0 over de finish: in hetzelfde pakket ronde 1 en de klok op 0 (30-09). Dat is de finish,
//      geen herstart; zonder eindtijd van de game geldt de laatste klokstand.
foreach (float finishFromGame in new[] { 120.4f, float.NaN })
{
    var (tr, ev) = NewStage();
    for (float t = 0.1f; t < 120.4f; t += RDt)
        tr.Update(new RallyFrame(RDt, 90, t, t * 25, 3010, false, float.NaN, 0, CarCondition.Good, ConditionArea.None));
    tr.Update(new RallyFrame(RDt, 90, 0f, 3010, 3010, true, finishFromGame, 0, CarCondition.Good, ConditionArea.None));
    tr.Update(new RallyFrame(RDt, 80, 0f, 3012, 3010, true, finishFromGame, 0, CarCondition.Good, ConditionArea.None));
    Check(tr.Phase == RallyStageTracker.State.Finished && ev.Count(e => e.Kind == RallyEventKind.StageAbandoned) == 0
          && MathF.Abs(tr.Stats.Time - 120.4f) < 0.06f,
        $"DR2-finish (eindtijd {(float.IsNaN(finishFromGame) ? "uit de klok" : "van de game")}): {tr.Phase}, {tr.Stats.Time:F2} s");
}

// The finish packet can contain the last distance, or reset it. Seal the furthest valid
// measurement exactly once, including when the final 50 metres arrive with the result.
foreach (float finalDistance in new[] { 1000f, 0f, float.NaN })
{
    var (tr, _) = NewStage();
    tr.Update(new RallyFrame(RDt, 90, 1, 10, 1000, false, float.NaN, 0, CarCondition.Good, ConditionArea.None));
    tr.Update(new RallyFrame(RDt, 90, 19, 950, 1000, false, float.NaN, 0, CarCondition.Good, ConditionArea.None));
    tr.Update(new RallyFrame(RDt, 90, 0, finalDistance, 1000, true, 20, 0, CarCondition.Good, ConditionArea.None));
    float expected = finalDistance == 1000 ? 1000 : 950;
    tr.Update(new RallyFrame(RDt, 60, 0, 1100, 1000, true, 20, 0, CarCondition.Good, ConditionArea.None));
    Check(tr.Stats.Distance == expected && tr.Stats.Length == expected && tr.Stats.Time == 20,
        $"finishafstand {finalDistance}: {tr.Stats.Distance} m blijft definitief");
}

// 23e. Assetto Corsa Rally geeft de lengte van de hele weg (9514 m), de proef is korter (4726 m):
//      bij de finish van de game telt wat er gereden is.
{
    var (tr, _) = NewStage();
    for (float t = 0.1f; t < 170f; t += RDt)
        tr.Update(new RallyFrame(RDt, 100, t, t / 170f * 4726f, 9514, false, float.NaN, 0, CarCondition.Good, ConditionArea.None));
    tr.Update(new RallyFrame(RDt, 60, 170f, 4726, 9514, true, 170f, 0, CarCondition.Good, ConditionArea.None));
    var st = tr.Stats;
    Check(MathF.Abs(st.Length - 4726f) < 5f && MathF.Abs(st.Distance - 4726f) < 5f && st.AverageSpeedKmh < 105f,
        $"ACR: lengte {st.Length:F0} m, afstand {st.Distance:F0} m, gemiddeld {st.AverageSpeedKmh:F0} km/h");
}

// 23f. Per kilometer tegen de beste run: km 2 kost 5 s, de rest gelijk; het laatste stuk telt ook.
{
    var (tr, ev) = NewStage();
    tr.Event += (_, e) => { if (e.Kind == RallyEventKind.StageStarted) tr.Reference = new RallyReference(new[] { 40f, 70f, 110f }, 140f, 3500f); };
    // Snelheid per km zo dat de tussentijden 40, 75, 115 en de finish 145 worden.
    float[] kmEnd = { 40f, 75f, 115f, 145f };
    float t = 0.1f, d = 0f;
    tr.Update(new RallyFrame(RDt, 0, 0.05f, 0, 3500, false, float.NaN, 0, CarCondition.Good, ConditionArea.None));
    for (int k = 0; k < 4; k++)
    {
        float start = k == 0 ? 0f : kmEnd[k - 1];
        float meters = k < 3 ? 1000f : 500f;
        float v = meters / (kmEnd[k] - start);
        while (t < kmEnd[k])
        {
            d += v * RDt;
            tr.Update(new RallyFrame(RDt, v * 3.6f, t, d, 3500, false, float.NaN, 0, CarCondition.Good, ConditionArea.None));
            t += RDt;
        }
    }
    tr.Update(new RallyFrame(RDt, 50, 145f, 3500, 3500, true, 145f, 0, CarCondition.Good, ConditionArea.None));
    var splits = ev.Where(e => e.Kind == RallyEventKind.Split).ToList();
    Check(splits.Count == 3 && MathF.Abs(splits[0].SectorDelta) < 0.2f && MathF.Abs(splits[1].SectorDelta - 5f) < 0.2f
          && MathF.Abs(splits[2].SectorDelta) < 0.2f && MathF.Abs(splits[2].Delta - 5f) < 0.2f,
        $"per km: {string.Join(", ", splits.Select(e => $"km {e.Value}: {e.SectorDelta:F1} (totaal {e.Delta:F1})"))}");
    Check(tr.Stats.WorstSectorKm == 2 && MathF.Abs(tr.Stats.WorstSectorLoss - 5f) < 0.2f,
        $"slechtste stuk: km {tr.Stats.WorstSectorKm}, {tr.Stats.WorstSectorLoss:F1} s");
}

// 23g. Van de weg: 4 s stil midden op de proef en weer verder. Een korte stop of de start telt niet.
{
    var (tr, ev) = NewStage();
    float t = 0.1f, d = 0f;
    void Drive(float seconds, float kmh)
    {
        for (float s = 0; s < seconds; s += RDt)
        {
            d += kmh / 3.6f * RDt;
            tr.Update(new RallyFrame(RDt, kmh, t, d, 5000, false, float.NaN, 0, CarCondition.Good, ConditionArea.None));
            t += RDt;
        }
    }
    Drive(4, 0);      // op de start
    Drive(40, 90);    // 1000 m
    Drive(1, 0);      // even stil: geen uitstapje
    Drive(5, 60);
    Drive(4, 0);      // van de weg
    Drive(5, 30);
    var offs = ev.Where(e => e.Kind == RallyEventKind.BackOnTheRoad).ToList();
    Check(offs.Count == 1 && tr.Stats.Offs == 1 && offs[0].Value >= 3.9f, $"één uitstapje ({offs.Count}, {(offs.Count > 0 ? offs[0].Value : 0):F1} s stil)");
}

// 23h. BeamNG zet de auto terug op de weg: één "teruggezet", en het wegrijden daarna is geen uitstapje.
//      Na een herstart is de oude stand van de teller geen nieuwe keer.
{
    var (tr, ev) = NewStage();
    float t = 0.1f, d = 0f;
    int recoveries = 0;
    void Drive(float seconds, float kmh)
    {
        for (float s = 0; s < seconds; s += RDt)
        {
            d += kmh / 3.6f * RDt;
            tr.Update(new RallyFrame(RDt, kmh, t, d, 5000, false, float.NaN, 0, CarCondition.Good, ConditionArea.None, recoveries));
            t += RDt;
        }
    }
    Drive(20, 90);    // 500 m
    Drive(3, 0);      // vast in de sloot
    recoveries = 1;   // het spel zet hem terug (met straftijd)
    Drive(2, 0);
    Drive(5, 40);
    Check(ev.Count(e => e.Kind == RallyEventKind.Recovered) == 1 && ev.Count(e => e.Kind == RallyEventKind.BackOnTheRoad) == 0
          && tr.Stats.Recoveries == 1, $"teruggezet: één gebeurtenis, geen uitstapje erbij ({string.Join(", ", ev.Select(e => e.Kind))})");
    // Herstart: de klok terug naar 0 met de oude teller nog even in het pakket.
    t = 0.1f; d = 0f;
    Drive(1, 30);
    recoveries = 0;
    Drive(1, 30);
    Check(ev.Count(e => e.Kind == RallyEventKind.Recovered) == 1 && tr.Stats.Recoveries == 0,
        "na de herstart telt de oude teller niet als teruggezet");
}

// ═══ pakketten ════════════════════════════════════════════════════════════
Console.WriteLine("── pakketten");

// 24. BeamNG PCB3.
{
    var p = new byte[BeamNGPacket.SizeWithDamage];
    void F(int o, float v) => BitConverter.GetBytes(v).CopyTo(p, o);
    void U(int o, uint v) => BitConverter.GetBytes(v).CopyTo(p, o);
    void S(int o, string v) => Encoding.UTF8.GetBytes(v).CopyTo(p, o);
    S(0, "PCB3"); U(4, 7); F(8, 12.5f); S(16, "Beam Monster"); S(64, "BMChassisPack"); S(96, "motorsports_playground");
    F(168, 0); F(172, 1); F(176, 0); F(180, 0); F(184, 0); F(188, 1);   // vooruit, omhoog
    for (int w = 0; w < 4; w++) F(268 + w * 4, 0.84f);                   // wielstraal
    F(304, 1234f);
    F(316, 0.7f); U(324, 1); F(328, 2.5f);                                // muur, andere auto
    F(360, 9000f); F(364, 9100f); F(368, 0f); F(372, 0f);                 // voor op de grond, achter los
    U(376, 0b11 | (1u << 8) | 0x8000);                                    // contact FL FR, band FL lek, alle vier gevonden
    F(380, 0.25f); U(384, 7); U(388, 2); F(392, 0.4f); U(396, 1); S(400, "Front Bumper");
    var pkt = BeamNGPacket.TryParse(p);
    Check(pkt != null && pkt.Version == 3, "PCB3 gelezen");
    var d = pkt!.ToDamage();
    Check(pkt.WheelContactKnown && pkt.WheelContact == 3 && pkt.TyresDeflated == 1 && pkt.WheelsBroken == 0,
        "wielen: contact voor, band linksvoor lek");
    Check(d != null && d.Destruction == 0.25f && d.PartsLost == 2 && d.LastLostPart == "Front Bumper"
          && d.AlignmentDamage == 0.4f && d.AlignmentAxle == 1, "schade per onderdeel gelezen");
    Check(pkt.WheelRadius.Max() == 0.84f && pkt.OtherGap == 2.5f, "wielstraal en omgeving uit PCB2 blijven kloppen");

    // Een PCB2-pakket (oude koppeling) wordt nog gelezen, zonder schade.
    var old = p[..BeamNGPacket.SizeWithProximity];
    S(0, "PCB2");
    Encoding.UTF8.GetBytes("PCB2").CopyTo(old, 0);
    var pkt2 = BeamNGPacket.TryParse(old);
    Check(pkt2 != null && pkt2.Version == 2 && pkt2.ToDamage() == null && !pkt2.WheelContactKnown, "PCB2 nog gelezen, zonder schade");
    Check(BeamNGPacket.TryParse(p[..400]) == null || BeamNGPacket.TryParse(p[..400])!.Version == 2,
        "afgekapt PCB3-pakket wordt niet als PCB3 gelezen");
    Check(float.IsNaN(pkt.DamageDealt), "PCB3: schade bij anderen onbekend");

    // PCB6: de schade bij anderen achteraan; afgekapt is het geen PCB6.
    var p6 = new byte[BeamNGPacket.SizeWithDealt];
    p.CopyTo(p6, 0);
    Encoding.UTF8.GetBytes("PCB6").CopyTo(p6, 0);
    BitConverter.GetBytes(23456f).CopyTo(p6, 688);
    BitConverter.GetBytes(4u).CopyTo(p6, 692);
    BitConverter.GetBytes(2u).CopyTo(p6, 696);
    var pkt6 = BeamNGPacket.TryParse(p6);
    Check(pkt6 != null && pkt6.Version == 6 && pkt6.DamageDealt == 23456f && pkt6.CarsHit == 4 && pkt6.CarsWrecked == 2
          && pkt6.ToDamage()!.LastLostPart == "Front Bumper", "PCB6 gelezen: schade bij anderen, geraakt, total loss");
    Check(BeamNGPacket.TryParse(p6[..BeamNGPacket.SizeWithRace]) == null, "afgekapt PCB6-pakket wordt niet gelezen");
}

// 25. DiRT Rally 2.0 (extradata 3, 66 floats).
{
    var f = new float[66];
    f[1] = 12.5f; f[2] = 345.6f; f[7] = 20f; f[29] = 0.8f; f[33] = 10f; f[37] = 650f; f[63] = 800f; f[65] = 6f;
    f[59] = 0; f[61] = 10840f; f[62] = 0f;
    f[17] = 1; f[18] = 2; f[19] = 3; f[20] = 4;          // vering: RL RR FL FR
    f[51] = 100; f[52] = 200; f[53] = 300; f[54] = 400;   // remmen: RL RR FL FR
    f[14] = 0; f[15] = 0; f[16] = 1;                      // vooruit
    f[11] = 1; f[12] = 0; f[13] = 0;                      // rechts
    f[8] = 0; f[9] = 0; f[10] = 20;                       // snelheid vooruit
    var bytes = new byte[DirtRally2UdpReader.PacketSize];
    Buffer.BlockCopy(f, 0, bytes, 0, bytes.Length);
    var t = DirtRally2UdpReader.Map(bytes, 1);
    Check(t.LapDistance == 345.6f && t.TrackLength == 10840f && t.CurrentLapTime == 12.5f && t.TrackName == "DR2 stage 10840 m",
        "DR2: proefafstand, lengte, tijd en naam");
    Check(t.RPM == 6500f && t.MaxRPM == 8000f && t.Gear == -1 && t.NumGears == 6, "DR2: toeren ×10, 10 is achteruit");
    Check(t.SuspensionTravel.SequenceEqual(new[] { 3f, 4f, 1f, 2f }) && t.BrakeTemp.SequenceEqual(new[] { 300f, 400f, 100f, 200f }),
        "DR2: wielen omgezet naar FL FR RL RR");
    Check(MathF.Abs(t.LocalVelocity[2] + 20f) < 0.01f && MathF.Abs(t.LocalVelocity[0]) < 0.01f, "DR2: vooruit is -z");
    Check(t.LastLapTime < 0 && t.LapsCompleted == 0, "DR2: nog niet uitgereden");
    f[59] = 1; f[62] = 245.3f;
    Buffer.BlockCopy(f, 0, bytes, 0, bytes.Length);
    t = DirtRally2UdpReader.Map(bytes, 2);
    Check(t.LapsCompleted == 1 && t.LastLapTime == 245.3f, "DR2: uitgereden met eindtijd");
    Check(t.SessionState == SessionState.TimeAttack && t.LapsInEvent == 0, "DR2: proef is time attack");
    f[59] = 1; f[60] = 4; f[61] = 1180f;
    Buffer.BlockCopy(f, 0, bytes, 0, bytes.Length);
    t = DirtRally2UdpReader.Map(bytes, 3);
    Check(t.SessionState == SessionState.Race && t.LapsInEvent == 4 && t.TrackName == "DR2 rallycross 1180 m",
        $"DR2: rallycross (4 ronden) is een race: {t.SessionState}, {t.LapsInEvent}, {t.TrackName}");
    f[61] = 0f;
    Buffer.BlockCopy(f, 0, bytes, 0, bytes.Length);
    Check(DirtRally2UdpReader.Map(bytes, 4).GameState == GameState.FrontEnd, "DR2: zonder lengte (uitslag, menu) wordt er niet gereden");
}

// 26. Richard Burns Rally (NGP, 664 bytes).
{
    var p = new byte[RbrUdpReader.PacketSize];
    void F(int o, float v) => BitConverter.GetBytes(v).CopyTo(p, o);
    void I(int o, int v) => BitConverter.GetBytes(v).CopyTo(p, o);
    var stage = new RbrUdpReader.RbrStageState();
    // progress_ (8) is geen afstand; de afstand is lengte min afstand tot het einde (20).
    F(152 + 24, 0.3f); F(536 + 24, 0.9f);                     // demperschade LF en RB
    I(4, 41); F(8, 0.1f); F(12, 0.2f); F(20, 6234.5f);
    RbrUdpReader.Map(p, stage);
    F(8, 110.7f); F(12, 88.8f); F(20, 5000f);
    I(44, 3); F(88, 25f);                                     // derde stand = tweede versnelling; 25 m/s
    F(152 + 48, 353.15f);                                     // band LF 80 °C (kelvin)
    var t = RbrUdpReader.Map(p, stage);
    Check(t.TrackName == "RBR stage 41" && t.LapDistance == 1234.5f && t.CurrentLapTime == 88.8f, "RBR: proef, afstand, tijd");
    Check(MathF.Abs(t.TrackLength - 6234.5f) < 0.01f, $"RBR: lengte = afstand tot het einde bij de start ({t.TrackLength})");
    Check(t.Gear == 2 && MathF.Abs(t.Speed - 25f) < 0.01f, $"RBR: versnelling {t.Gear}, snelheid {t.Speed}");
    Check(t.SuspensionDamage[0] == 0.3f && t.SuspensionDamage[3] == 0.9f && MathF.Abs(t.TyreTemp[0] - 80f) < 0.01f,
        "RBR: demperschade per wiel, temperatuur in °C");
    I(44, 0);
    Check(RbrUdpReader.Map(p, stage).Gear == -1, "RBR: 0 is achteruit");
    F(8, 560f); F(20, 0f); F(12, 300f);
    t = RbrUdpReader.Map(p, stage);
    Check(t.LapsCompleted == 1 && t.LastLapTime == 300f && t.LapDistance == 6234.5f, "RBR: over de finish, eindtijd vast, hele proef gereden");
    F(12, 305f);
    Check(RbrUdpReader.Map(p, stage).LastLapTime == 300f, "RBR: klok loopt door, eindtijd blijft");
    F(8, 1f); F(20, 6233.5f); F(12, 0.5f);
    Check(RbrUdpReader.Map(p, stage).LapsCompleted == 0, "RBR: herstart, niet meer uitgereden");
    Check(stage.DamperHealth == null, "RBR: dempers 0,3 en 0,9 zeggen niets over de betekenis");

    // Dempers: staat alles op 1 bij een nieuwe auto, dan is het gezondheid en wordt het omgedraaid.
    var fresh = new RbrUdpReader.RbrStageState();
    for (int w = 0; w < 4; w++) F(152 + w * 128 + 24, 1f);
    t = RbrUdpReader.Map(p, fresh);
    Check(fresh.DamperHealth == true && t.SuspensionDamage.All(x => x == 0f), "RBR: alle dempers 1 = gezond, schade 0");
    F(152 + 24, 0.4f);
    t = RbrUdpReader.Map(p, fresh);
    Check(MathF.Abs(t.SuspensionDamage[0] - 0.6f) < 0.001f && t.SuspensionDamage[1] == 0f, $"RBR: 0,4 gezond = 0,6 schade ({t.SuspensionDamage[0]})");
    var clean = new RbrUdpReader.RbrStageState();
    for (int w = 0; w < 4; w++) F(152 + w * 128 + 24, 0f);
    RbrUdpReader.Map(p, clean);
    F(152 + 24, 0.3f);
    t = RbrUdpReader.Map(p, clean);
    Check(clean.DamperHealth == false && MathF.Abs(t.SuspensionDamage[0] - 0.3f) < 0.001f, "RBR: bij de start 0 = schade, 0,3 blijft 0,3");
}

// 27. Assetto Corsa Rally (ACC-indeling; klok als tekst, afstand, temperaturen in kelvin).
{
    var p = new byte[AcrSharedMemoryReader.PhysicsBytes];
    var g = new byte[AcrSharedMemoryReader.GraphicsBytes];
    var s = new byte[AcrSharedMemoryReader.StaticBytes];
    void F(byte[] b, int o, float v) => BitConverter.GetBytes(v).CopyTo(b, o);
    void I(byte[] b, int o, int v) => BitConverter.GetBytes(v).CopyTo(b, o);
    void W(byte[] b, int o, int chars, string v)
    {
        Array.Clear(b, o, chars * 2);
        Encoding.Unicode.GetBytes(v).CopyTo(b, o);
    }
    W(s, 68, 33, "Subaru Impreza S3"); W(s, 134, 33, "Wales Cwmbiga"); F(s, 520, 12077.9f);
    I(p, 588, 6750); I(p, 16, 4); I(p, 20, 5200); F(p, 28, 90f);
    for (int w = 0; w < 4; w++) { F(p, 348 + w * 4, 373.15f); F(p, 696 + w * 4, 323.15f); }
    F(p, 44, 0.5f); F(p, 52, 0.3f); F(p, 576, 25f);
    var stage = new AcrSharedMemoryReader.AcrStageState();
    int packet = 0;
    TelemetryData Frame(string clock, float dist)
    {
        W(g, 12, 15, clock); F(g, 156, dist); I(g, 0, ++packet);
        return AcrSharedMemoryReader.Map(p, g, s, stage)!;
    }

    var t = Frame("00:00.000", 120f);
    Check(t.TrackName == "Wales Cwmbiga" && t.CarName == "Subaru Impreza S3" && MathF.Abs(t.TrackLength - 12077.9f) < 0.1f,
        "ACR: proef, auto en lengte uit de statische pagina");
    Check(t.CurrentLapTime == 0 && t.LapDistance == 0 && t.LapsCompleted == 0, "ACR: voor de start: klok en afstand nul");
    Check(t.Gear == 3 && MathF.Abs(t.BrakeTemp[0] - 100f) < 0.01f && MathF.Abs(t.TyreTemp[3] - 50f) < 0.01f,
        $"ACR: versnelling {t.Gear}, temperaturen van kelvin naar °C ({t.BrakeTemp[0]:F1}, {t.TyreTemp[3]:F1})");
    Check(MathF.Abs(t.LocalAcceleration[0] - 4.905f) < 0.01f && MathF.Abs(t.LocalAcceleration[2] + 2.943f) < 0.01f
          && t.LocalVelocity[2] == -25f, "ACR: assen zoals AMS2 (links +x, vooruit -z)");
    t = Frame("00:00.050", 121f);
    t = Frame("01:23.456", 2121f);
    Check(MathF.Abs(t.CurrentLapTime - 83.456f) < 0.001f && MathF.Abs(t.LapDistance - 2001.25f) < 0.5f,
        $"ACR: klok als tekst ({t.CurrentLapTime:F3} s), afstand vanaf de start ({t.LapDistance:F1} m)");
    t = Frame("08:40.467", 11700f);
    t = Frame("08:40.467", 11703f);
    Check(t.LapsCompleted == 0, "ACR: klok 3 m stil is nog geen finish");
    t = Frame("08:40.467", 11710f);
    Check(t.LapsCompleted == 1 && MathF.Abs(t.LastLapTime - 520.467f) < 0.001f, $"ACR: klok stil en de auto rijdt door: finish ({t.LastLapTime:F3})");
    I(g, 0, packet);  // pauze: de graphics-pagina staat stil
    var pausedStage = new AcrSharedMemoryReader.AcrStageState();
    W(g, 12, 15, "02:00.000"); F(g, 156, 3000f); AcrSharedMemoryReader.Map(p, g, s, pausedStage);
    F(g, 156, 3010f); var paused = AcrSharedMemoryReader.Map(p, g, s, pausedStage)!;
    Check(paused.LapsCompleted == 0 && pausedStage.JoinedLate, "ACR: stilstaand pakket is geen finish; halverwege erbij gekomen");
    t = Frame("00:00.000", 90f);
    Check(t.LapsCompleted == 0 && float.IsNaN(stage.FinishTime), "ACR: herstart zet de proef terug");
    Check(AcrSharedMemoryReader.ParseClock("1:02:03.5") == 3723.5f && AcrSharedMemoryReader.ParseClock("") == 0f
          && AcrSharedMemoryReader.ParseClock("--:--") == 0f, "ACR: klokteksten");
    I(p, 588, 0);
    Check(AcrSharedMemoryReader.Map(p, g, s, stage) == null, "ACR: niemand in de auto (menu, uitslag): geen frame");
}

// 28. Assetto Corsa EVO (eigen indeling; sessies uit de graphics-pagina, de laatste raceronde die de teller mist).
{
    var p = new byte[AcEvoSharedMemoryReader.PhysicsBytes];
    var g = new byte[AcEvoSharedMemoryReader.GraphicsBytes];
    var s = new byte[AcEvoSharedMemoryReader.StaticBytes];
    void F(byte[] b, int o, float v) => BitConverter.GetBytes(v).CopyTo(b, o);
    void I(byte[] b, int o, int v) => BitConverter.GetBytes(v).CopyTo(b, o);
    void U(byte[] b, int o, ulong v) => BitConverter.GetBytes(v).CopyTo(b, o);
    void T(byte[] b, int o, int length, string v)
    {
        Array.Clear(b, o, length);
        Encoding.UTF8.GetBytes(v).CopyTo(b, o);
    }
    T(s, 0, 15, "1.0"); T(s, 15, 15, "0.9.1"); T(s, 36, 33, "Practice"); I(s, 88, 4);
    T(s, 136, 33, "Circuit de Spa Francorchamps"); T(s, 169, 33, "GP"); F(s, 204, 7004f);
    I(g, 4, 2); T(g, 3086, 33, "Ferrari 296 GT3"); T(g, 3020, 33, "André"); T(g, 3053, 33, "de Jong");
    F(g, 3928, 120f); F(g, 196, 30f); I(g, 2392, 10);
    U(g, 24, 77); U(g, 32, 99); U(g, 3940 + 2 * 16, 77); U(g, 3940 + 2 * 16 + 8, 99);
    F(g, 3124 + 2 * 12, 10f); F(g, 3124 + 2 * 12 + 4, 1f); F(g, 3124 + 2 * 12 + 8, 20f);
    T(g, 2476, 33, "Session"); I(g, 1388, 1); g[3119] = 1; g[3120] = 1;
    I(p, 588, 8000); I(p, 16, 3); F(p, 44, 0.5f); F(p, 52, 0.3f); F(p, 576, 25f); F(p, 268, 55f); F(p, 272, 65f);
    F(g, 220 + 24, 80f); F(g, 220 + 28, 75f); F(g, 220 + 32, 70f);           // linksvoor: binnenkant 80, buitenkant 70
    F(g, 476 + 24, 81f); F(g, 476 + 32, 71f);                                // rechtsvoor: binnenkant 81, buitenkant 71
    var state = new AcEvoSharedMemoryReader.EvoState();
    int packet = 0;
    TelemetryData Frame()
    {
        I(g, 0, packet += 10); I(p, 0, packet);
        return AcEvoSharedMemoryReader.Map(p, g, s, state)!;
    }
    void Drive(float kmh, int location) { F(p, 28, kmh); I(g, 1388, location); g[3119] = g[3120] = (byte)(location is 1 or 2 or 3 ? 1 : 0); }

    var t = Frame();
    Check(t.SessionState == SessionState.Practice && t.TrackName == "Circuit de Spa Francorchamps" && t.TrackLength == 7004f
          && t.CarName == "Ferrari 296 GT3" && t.PlayerName == "André de Jong", $"EVO: sessie, baan, auto en naam in UTF-8 ({t.PlayerName})");
    Check(t.PitMode == PitMode.InGarage && t.LapsCompleted == 0 && MathF.Abs(t.FuelLevel - 0.25f) < 0.001f && t.Gear == 2,
        $"EVO: in de box bij de start: garage, brandstof 30 van 120 l ({t.PitMode})");
    Check(t.WorldPosition[0] == 10f && t.WorldPosition[2] == 20f && MathF.Abs(t.RideHeight[0] - 5.5f) < 0.0001f
          && MathF.Abs(t.RideHeight[3] - 6.5f) < 0.0001f, "EVO: positie uit de rij met het id van de speler; rijhoogte van mm naar cm (AMS2)");
    Check(t.OtherCars.Length == 0 && t.Participants.Length == 0 && t.WorldMirrored, "EVO: alleen de speler: geen andere auto's");
    U(g, 3940 + 5 * 16, 5); U(g, 3940 + 5 * 16 + 8, 6); F(g, 3124 + 5 * 12, 30f); F(g, 3124 + 5 * 12 + 4, 2f); F(g, 3124 + 5 * 12 + 8, 40f);
    F(g, 3124 + 7 * 12, 50f); F(g, 3124 + 7 * 12 + 8, 60f);               // een rij zonder id: geen auto
    t = Frame();
    Check(t.OtherCars is [{ X: 30f, Y: 2f, Z: 40f } other] && other.Id == "5-6" && t.Participants.Length == 0,
        $"EVO: de andere auto's als plek met hun id, zonder naam (geen deelnemers): {t.OtherCars.Length}");
    Check(t.TyreTempLeft[0] == 70f && t.TyreTempRight[0] == 80f && t.TyreTempLeft[1] == 81f && t.TyreTempRight[1] == 71f && t.TyreTempCenter[0] == 75f,
        "EVO: loopvlak links/rechts gezien vanuit de auto (links op de linkerwielen is de buitenkant)");
    Check(MathF.Abs(t.LocalAcceleration[0] - 4.905f) < 0.01f && MathF.Abs(t.LocalAcceleration[2] + 2.943f) < 0.01f && t.LocalVelocity[2] == -25f,
        "EVO: assen zoals AMS2 (links +x, vooruit -z)");

    Drive(60f, 1); t = Frame();
    Check(t.PitMode == PitMode.DrivingOutOfGarage, "EVO: de pitstraat uit");
    Drive(200f, 4); I(g, 188, 100_000); t = Frame();
    Check(t.PitMode == PitMode.None && t.CurrentLapTime == 100f && t.LapsCompleted == 0, "EVO: op de baan in de outlap: de klok loopt vanuit de box");
    I(g, 188, 500); t = Frame();
    Check(t.CurrentLapTime == 0.5f && t.LapsCompleted == 1 && t.LastLapTime == 100f,
        $"EVO: de eerste keer over de lijn: de outlap telt als ronde 1, zoals in AMS2 ({t.LapsCompleted}, {t.LastLapTime})");
    I(g, 188, 143_000); t = Frame();
    I(g, 2384, 1); I(g, 2396, 143_289); I(g, 188, 100); t = Frame();
    Check(t.LapsCompleted == 2 && t.CurrentLap == 3 && MathF.Abs(t.LastLapTime - 143.289f) < 0.001f, $"EVO: eerste vliegende ronde ({t.LastLapTime:F3})");
    I(g, 188, 50_000); t = Frame(); t = Frame(); t = Frame(); t = Frame();
    I(g, 2396, 142_242); t = Frame();                                      // de tijd een frame voor de teller
    I(g, 2384, 2); t = Frame(); t = Frame(); t = Frame(); t = Frame();
    Check(t.LapsCompleted == 3, $"EVO: tijd en teller in verschillende frames: één ronde ({t.LapsCompleted})");
    Check(t.Position == 0, "EVO: buiten de race geen positie (de game geeft daar onzin)");

    Drive(80f, 2); t = Frame();
    Check(t.PitMode == PitMode.DrivingIntoPits, "EVO: pitingang");
    Drive(40f, 1); g[3119] = 0; t = Frame();
    Check(t.PitMode == PitMode.DrivingIntoPits, "EVO: in de pitstraat op weg naar de box");
    Drive(1f, 1); t = Frame();
    Check(t.PitMode == PitMode.InPit, "EVO: stil in de box");
    F(p, 28, 3f); g[3119] = 0; t = Frame();
    Check(t.PitMode == PitMode.InPit, "EVO: de box-vlag knippert en de auto kruipt: nog steeds de stop");
    Drive(20f, 1); g[3119] = 0; t = Frame();
    Check(t.PitMode == PitMode.DrivingOutOfPits, "EVO: na de stop de pitstraat uit");
    Drive(70f, 3); t = Frame();
    Drive(150f, 4); t = Frame();
    Check(t.PitMode == PitMode.None, "EVO: terug op de baan");

    // Volgende sessie: de statische pagina blijft "Practice", de graphics-pagina toont het einde en het begin.
    T(g, 2476, 33, "Waiting_For_PitBox"); t = Frame();
    T(g, 2476, 33, "Ended"); Drive(0f, 1); t = Frame();
    T(g, 2476, 33, "Waiting_For_Start"); I(g, 2384, 0); I(g, 2396, 0); I(g, 188, 9_000); t = Frame();
    Check(t.SessionState == SessionState.Qualify && t.PitMode == PitMode.InGarage && t.LapsCompleted == 0 && t.CurrentLapTime == 9f
          && t.RaceState == RaceState.NotStarted, $"EVO: tweede van vier sessies is de kwalificatie ({t.SessionState})");
    T(g, 2476, 33, "Ended"); t = Frame();
    T(g, 2476, 33, "Session"); t = Frame();
    Check(t.SessionState == SessionState.Practice && t.RaceState == RaceState.Racing, $"EVO: derde sessie: warm-up als training ({t.SessionState})");
    T(g, 2476, 33, "Ended"); t = Frame();
    T(g, 2476, 33, ""); I(g, 2544, 10); I(g, 188, 0); Drive(0f, 4); I(g, 2388, 9); t = Frame();
    Check(t.SessionState == SessionState.Race && t.LapsInEvent == 10 && t.Position == 9 && t.PitMode == PitMode.None,
        $"EVO: race met 10 ronden, op de grid ({t.SessionState}, P{t.Position})");
    T(g, 2476, 33, "Start_Countdown_Lights_On"); t = Frame();
    Check(t.RaceState == RaceState.NotStarted && t.CurrentLapTime == 0f && t.LapsCompleted == 0, "EVO: startlichten: nog niet begonnen");
    T(g, 2476, 33, "Session"); I(g, 188, 400); Drive(80f, 4); t = Frame();
    Check(t.RaceState == RaceState.Racing && t.CurrentLapTime == 0.4f, "EVO: lichten uit: de raceklok loopt");

    I(g, 2384, 9); I(g, 2396, 143_427); I(g, 188, 100); t = Frame();
    Check(t.LapsCompleted == 9, "EVO: ronde 9");
    Check(!t.LeaderFinished, "EVO: de leider is nog niet binnen");
    I(g, 188, 145_000); T(g, 2476, 33, "Overtime_Waiting_For_Others"); t = Frame(); t = Frame(); t = Frame(); t = Frame();
    Check(t.LeaderFinished && t.RaceState == RaceState.Racing, "EVO: de leider is binnen, de speler rijdt nog");
    I(g, 2396, 145_644); I(g, 188, 120); T(g, 2476, 33, "Waiting_For_PitBox"); t = Frame();
    Check(t.LapsCompleted == 9 && t.RaceState == RaceState.Finished, "EVO: over de finish; de teller blijft op 9");
    t = Frame(); t = Frame(); t = Frame(); t = Frame();
    Check(t.LapsCompleted == 10 && MathF.Abs(t.LastLapTime - 145.644f) < 0.001f, $"EVO: de laatste ronde telt toch ({t.LapsCompleted})");

    I(g, 2404, 9); t = Frame();
    Check(t.HighestFlag == FlagColour.BlackOrangeCircle, "EVO: oranje cirkel bij schade");
    I(g, 2404, 2); t = Frame();
    Check(t.HighestFlag == FlagColour.Green, "EVO: groen");
    I(g, 2404, 10); t = Frame();
    Check(t.HighestFlag == FlagColour.None, "EVO: rood-geel gestreept (glad) bestaat in AMS2 niet");
    I(g, 4, 3); I(p, 588, 0); t = Frame();
    Check(t.GameState == GameState.IngamePaused && t.MaxRPM == 8000f, "EVO: pauze; het toerental-maximum blijft het laatste echte");
    I(g, 4, 2); U(g, 8, 5); U(g, 16, 6); t = Frame();
    Check(t.ViewingOtherCar, "EVO: de camera op een andere auto");
    U(g, 8, 77); U(g, 16, 99);
    I(g, 2384, 0); t = Frame();
    Check(t.SessionState == SessionState.Race && t.LapsCompleted == 0, "EVO: herstart van dezelfde sessie: blijft de race");
    I(g, 4, 0);
    Check(AcEvoSharedMemoryReader.Map(p, g, s, state) == null, "EVO: menu (status OFF): geen frame");
    Check(AcEvoSharedMemoryReader.SessionKindFor(0, false, 1, "Hotlap", 0) == SessionState.TimeAttack
          && AcEvoSharedMemoryReader.SessionKindFor(0, false, 2, "Qualifying", 0) == SessionState.Qualify
          && AcEvoSharedMemoryReader.SessionKindFor(1, false, 2, "Practice", 0) == SessionState.Practice, "EVO: soort sessie");
    Check(!PitCrewSharp.Core.Setup.SetupCatalog.IsAc("Assetto Corsa EVO") && PitCrewSharp.Core.Setup.SetupCatalog.IsAc("Assetto Corsa"),
        "EVO is voor Carlo geen AC (geen AC-setupbestanden)");
}

Console.WriteLine(failures == 0 ? "ALLES GOED" : $"{failures} MISLUKT");
return failures == 0 ? 0 : 1;

/// <summary>Een monstertruck die de scorer op 60 Hz frames voert.</summary>
sealed class Truck
{
    const float Dt = 1f / 60f;
    const float G = 9.81f;
    readonly DestructionScorer _scorer;
    public float Time;
    public Vector3 Pos;
    public float Pitch, Roll, Yaw;
    public VehicleDamage Damage = VehicleDamage.None;
    public float OtherGap = float.NaN;
    public float Collision;
    public float Dealt = float.NaN;
    public int Wrecked;

    public Truck(DestructionScorer scorer) => _scorer = scorer;

    public static Vector3 Rotate(Vector3 v, float yawDeg, float pitchDeg, float rollDeg)
    {
        float r(float d) => d * MathF.PI / 180f;
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, r(yawDeg))
              * Quaternion.CreateFromAxisAngle(Vector3.UnitX, r(pitchDeg))
              * Quaternion.CreateFromAxisAngle(Vector3.UnitY, r(rollDeg));
        return Vector3.Transform(v, q);
    }

    void Send(Vector3 velocity, int contact)
    {
        var f = Rotate(Vector3.UnitY, Yaw, Pitch, Roll);
        var u = Rotate(Vector3.UnitZ, Yaw, Pitch, Roll);
        _scorer.Update(new StuntFrame(Time, Pos, velocity, f, u, contact, true, Damage, OtherGap, Collision, Dealt, Wrecked));
    }

    Vector3 Heading(float speed) => Rotate(Vector3.UnitY, Yaw, 0, 0) * speed;

    public void Drive(float seconds, float speed, int contact = 15, float yawRateDeg = 0, float rollDeg = 0,
                      bool duplicateFrames = false)
    {
        Roll = rollDeg != 0 ? rollDeg : (contact == 0 ? Roll : 0f);
        if (contact != 0 && rollDeg == 0 && MathF.Abs(Pitch % 360f) < 1f) Pitch = 0f;
        int steps = (int)MathF.Round(seconds / Dt);
        for (int i = 0; i < steps; i++)
        {
            Time += Dt;
            Yaw += yawRateDeg * Dt;
            var v = Heading(speed);
            Pos += v * Dt;
            Send(v, contact);
            if (duplicateFrames) Send(v, contact);
        }
    }

    /// <summary>Een sprong met deze verticale snelheid; de draaiing gaat gelijkmatig over de vlucht.</summary>
    public (float Air, float Height, float Distance) Jump(float vz, float pitchDeg = 0, float rollDeg = 0,
                                                         bool landOnRoof = false, bool landCrooked = false)
    {
        float speed = 15f;
        var start = Pos;
        float air = 2f * vz / G;
        int steps = (int)MathF.Round(air / Dt);
        float z = 0, v = vz, maxZ = 0;
        for (int i = 0; i < steps; i++)
        {
            Time += Dt;
            v -= G * Dt;
            z = MathF.Max(0f, z + v * Dt);
            maxZ = MathF.Max(maxZ, z);
            Pitch += pitchDeg / steps;
            Roll += rollDeg / steps;
            var h = Heading(speed);
            Pos = new Vector3(Pos.X + h.X * Dt, Pos.Y + h.Y * Dt, z);
            Send(new Vector3(h.X, h.Y, v), 0);
        }
        Pos = Pos with { Z = 0 };
        int contact = landOnRoof ? 0 : 15;
        if (landCrooked) contact = StuntFrame.FrontLeft | StuntFrame.RearLeft;
        // Neergekomen: nog even in deze houding (gedragen, dus geen vrije val meer).
        for (int i = 0; i < 12; i++)
        {
            Time += Dt;
            var h = Heading(landOnRoof ? 2f : speed);
            Pos += h * Dt;
            Send(h, contact);
        }
        if (landCrooked) { Roll = 0; }
        var flat = new Vector2(Pos.X - start.X, Pos.Y - start.Y);
        return (air, maxZ, flat.Length());
    }

    /// <summary>Het voertuig resetten in het spel: de speltijd begint opnieuw.</summary>
    public void ResetVehicle()
    {
        Time = 0f;
        Pitch = Roll = 0f;
    }
}
