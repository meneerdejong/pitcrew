// Simulatietest van DriftScorer: synthetische ritten op 20 Hz (zoals de app leest),
// elk met een verwachte uitkomst volgens de regels in DriftScorer.
using PitCrewSharp.Core.Drift;
using PitCrewSharp.Core.Models;

const float Dt = 0.05f;
var failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "OK   " : "FAIL ") + what);
    if (!ok) failures++;
}

// Een rit is een reeks stukken: (seconden, hoek aan het begin, hoek aan het eind, km/h, gas, botsing).
// prox geeft per seconde sinds het begin terug hoe krap het op dat moment is.
(DriftScorer Scorer, List<DriftEvent> Events) RideProx(Func<float, DriftProximity> prox,
    params (float Seconds, float From, float To, float Kmh, float Throttle, float Collision)[] parts)
{
    var scorer = new DriftScorer();
    var events = new List<DriftEvent>();
    scorer.Event += (_, e) => events.Add(e);
    float previousKmh = parts.Length > 0 ? parts[0].Kmh : 0f;
    float elapsed = 0f;
    foreach (var p in parts)
    {
        int steps = (int)MathF.Round(p.Seconds / Dt);
        for (int i = 0; i < steps; i++)
        {
            float progress = steps == 1 ? 1 : i / (float)(steps - 1);
            // Wrappen naar -180..180, zodat een rit die helemaal rondgaat als 40 -> 400
            // opgeschreven kan worden; de scorer krijgt de hoek zoals het spel hem geeft.
            float angle = Wrap(p.From + (p.To - p.From) * progress);
            float kmh = previousKmh + (p.Kmh - previousKmh) * progress;
            scorer.Update(Dt, angle, kmh, p.Throttle, p.Collision, prox(elapsed));
            elapsed += Dt;
        }
        previousKmh = p.Kmh;
    }
    return (scorer, events);
}

(DriftScorer Scorer, List<DriftEvent> Events) Ride(params (float Seconds, float From, float To, float Kmh, float Throttle, float Collision)[] parts)
    => RideProx(_ => DriftProximity.None, parts);

// Een muur op zoveel meter, en een andere auto die zelf ook dwars staat.
DriftProximity Wall(float meters) =>
    DriftProximity.None with { WallNearest = meters, WallLeft = meters, WallBearingDeg = -90f };
DriftProximity Other(float gap, float slipDeg = 35f, float speedMs = 20f) =>
    DriftProximity.None with { OtherCount = 1, OtherGap = gap, OtherBearingDeg = 80f,
                               OtherSpeed = speedMs, OtherSlipDeg = slipDeg };
int Count(List<DriftEvent> ev, DriftEventKind kind) => ev.Count(e => e.Kind == kind);

static float Wrap(float deg)
{
    while (deg > 180f) deg -= 360f;
    while (deg <= -180f) deg += 360f;
    return deg;
}

// 1. Rechtdoor: niets.
{
    var (s, ev) = Ride((10, 0, 0, 120, 1, 0));
    s.Finish();
    Check(s.Stats.TotalPoints == 0 && ev.Count == 0, "rechtdoor rijden: geen punten, geen gebeurtenissen");
}

// 2. Korte schok van 20° (0,15 s): geen drift.
{
    var (s, ev) = Ride((1, 0, 0, 80, 1, 0), (0.15f, 20, 20, 80, 1, 0), (2, 0, 0, 80, 1, 0));
    s.Finish();
    Check(s.Stats.TotalPoints == 0 && Count(ev, DriftEventKind.DriftStarted) == 0, "schok korter dan 0,25 s telt niet");
}

// 3. Eén nette drift: 40° bij 80 km/h, 3 s, dan rechttrekken.
{
    var (s, ev) = Ride((3, 40, 40, 80, 0.8f, 0), (3, 2, 2, 80, 0.5f, 0));
    // 3 s dwars, waarvan 0,25 s opbouw; 100 × 1,0 × 0,8 = 80 punten per seconde.
    float expected = 80f * (3f - 0.25f);
    Check(s.Stats.ChainsBanked == 1, $"nette drift wordt bijgeschreven (ketens: {s.Stats.ChainsBanked})");
    Check(MathF.Abs(s.Stats.TotalPoints - expected) < 10f, $"punten ≈ {expected}: {s.Stats.TotalPoints:F0}");
    Check(MathF.Abs(s.Stats.AverageAngleDeg - 40f) < 1f && s.Stats.MaxSpeedKmh == 80f, "gemiddelde hoek en topsnelheid");
    Check(Count(ev, DriftEventKind.ChainBanked) == 1 && Count(ev, DriftEventKind.NewBestChain) == 1, "gebeurtenissen: verzilverd + nieuw record");
}

// 4. Richtingswissel binnen een ketting: vermenigvuldiger 1,375.
float chainedPoints;
{
    var (s, ev) = Ride((2, 40, 40, 80, 0.8f, 0), (0.3f, 40, -40, 80, 0.8f, 0), (2, -40, -40, 80, 0.8f, 0), (3, 0, 0, 80, 0.5f, 0));
    chainedPoints = s.Stats.TotalPoints;
    Check(Count(ev, DriftEventKind.DirectionChange) == 1 && s.Stats.Transitions == 1, "links-rechts telt als richtingswissel");
    Check(ev.First(e => e.Kind == DriftEventKind.DirectionChange).Multiplier == 1.375f, "vermenigvuldiger na wissel = 1,375");
    Check(s.Stats.ChainsBanked == 1, "één ketting, niet twee losse drifts");
}

// 5. Dezelfde twee drifts met 2 s ertussen: twee kettingen, geen bonus → minder punten.
{
    var (s, ev) = Ride((2, 40, 40, 80, 0.8f, 0), (2.5f, 0, 0, 80, 0.8f, 0), (2, -40, -40, 80, 0.8f, 0), (3, 0, 0, 80, 0.5f, 0));
    Check(s.Stats.ChainsBanked == 2 && s.Stats.Transitions == 0, "gat van meer dan 1,5 s: twee kettingen");
    Check(s.Stats.TotalPoints < chainedPoints, $"los rijden levert minder op ({s.Stats.TotalPoints:F0} < {chainedPoints:F0})");
}

// 6. Spin midden in de ketting: alles kwijt, spin één keer geteld.
{
    // Echte spin: dwars blijven staan terwijl de snelheid wegvalt. De hoek blijft staan
    // tot de auto praktisch stilstaat - zo ziet telemetrie van een spin er ook uit.
    var (s, ev) = Ride((2, 40, 40, 80, 0.8f, 0), (0.5f, 40, 170, 60, 0.8f, 0),
                       (1.5f, 170, 170, 15, 0, 0), (2, 0, 0, 0, 0, 0));
    s.Finish();
    Check(s.Stats.TotalPoints == 0 && s.Stats.ChainsLost == 1, "spin: ketting kwijt, niets bijgeschreven");
    Check(s.Stats.Spins == 1 && Count(ev, DriftEventKind.ChainLostSpin) == 1, $"spin één keer geteld (spins: {s.Stats.Spins})");
}

// 7. Tik midden in de drift zonder snelheid te verliezen (0.8.4): de ketting blijft, met stijlpunten. Een blijvende
//    waarde (zoals AMS2) telt maar één keer.
{
    var (s, ev) = Ride((2, 40, 40, 80, 0.8f, 0), (0.05f, 40, 40, 80, 0.8f, 900), (3, 40, 40, 80, 0.8f, 900), (3, 0, 0, 80, 0.5f, 900));
    s.Finish();
    Check(Count(ev, DriftEventKind.ChainLostHit) == 0 && s.Stats.Hits == 1, $"tik één keer geteld, ketting blijft (hits: {s.Stats.Hits})");
    var touch = ev.FirstOrDefault(e => e.Kind == DriftEventKind.Contact);
    Check(s.Stats.CleanTouches == 1 && touch.Value >= DriftScorer.CleanTouchPoints, $"schone tik levert stijlpunten op: {touch.Value:F0}");
    Check(s.Stats.ChainsBanked == 1, "na de klap kan een nieuwe ketting gewoon verzilverd worden");
}

// 8. Oude botsingswaarde al bij de start (AMS2 na eerdere klap): geen valse klap.
{
    var (s, ev) = Ride((3, 40, 40, 80, 0.8f, 1200), (3, 0, 0, 80, 0.5f, 1200));
    Check(s.Stats.Hits == 0 && s.Stats.ChainsBanked == 1, "blijvende oude botsingswaarde telt niet");
}

// 9. Veel wissels: vermenigvuldiger stopt bij ×5, punten per seconde onder het plafond.
{
    var parts = new List<(float, float, float, float, float, float)>();
    for (int i = 0; i < 30; i++)
    {
        float sign = i % 2 == 0 ? 1 : -1;
        parts.Add((1.2f, 45 * sign, 45 * sign, 200, 1, 0));
        parts.Add((0.3f, 45 * sign, -45 * sign, 200, 1, 0));
    }
    parts.Add((3, 0, 0, 200, 0.5f, 0));
    var (s, ev) = Ride(parts.ToArray());
    Check(ev.Where(e => e.Kind is DriftEventKind.Transition or DriftEventKind.DirectionChange).Max(e => e.Multiplier) == DriftScorer.MaxMultiplier,
        "vermenigvuldiger begrensd op ×5");
    float perSecond = s.Stats.TotalPoints / s.Stats.DriftSeconds;
    Check(perSecond <= DriftScorer.MaxPointsPerSecond, $"punten per drift-seconde {perSecond:F0} ≤ plafond {DriftScorer.MaxPointsPerSecond}");
}

// 10. Gas los tijdens de drift: coachmoment, één keer per drift.
{
    var (s, ev) = Ride((1, 40, 40, 80, 0.8f, 0), (1, 40, 40, 80, 0f, 0), (3, 0, 0, 80, 0.5f, 0));
    Check(Count(ev, DriftEventKind.ThrottleLifted) == 1, "gas los gemeld, één keer");
}

// 11. Te weinig en te veel hoek.
{
    var (_, shallow) = Ride((2, 15, 15, 80, 0.8f, 0), (3, 0, 0, 80, 0.5f, 0));
    var (_, deep) = Ride((2, 85, 85, 80, 0.8f, 0), (3, 0, 0, 80, 0.5f, 0));
    Check(Count(shallow, DriftEventKind.AngleTooShallow) == 1 && Count(deep, DriftEventKind.AngleTooDeep) == 1, "te weinig / te veel hoek gemeld");
}

// 12. Afremmen onder 20 km/h beëindigt de drift en verzilvert.
{
    var (s, _) = Ride((2, 40, 40, 60, 0.8f, 0), (1, 40, 40, 15, 0.2f, 0));
    Check(s.Stats.ChainsBanked == 1 && s.Phase == DriftScorer.State.Idle, "stilvallen verzilvert de ketting");
}

// 12b. Een muur: de snelheid valt binnen één frame weg, zonder botsingswaarde.
{
    var scorer = new DriftScorer();
    var events = new List<DriftEvent>();
    scorer.Event += (_, e) => events.Add(e);
    for (int i = 0; i < 60; i++) scorer.Update(Dt, 40, 90, 0.8f, 0);   // dwars op 90 km/h
    scorer.Update(Dt, 40, 30, 0f, 0);                                   // klap: 90 -> 30 km/h
    scorer.Finish();
    Check(Count(events, DriftEventKind.ChainLostHit) == 1 && scorer.Stats.Hits == 1,
        "snelheid valt weg zonder botsingswaarde: toch een klap");
    Check(scorer.Stats.TotalPoints == 0, "klap kost de ketting");
}

// 12c. Hard remmen is geen klap: 100 -> 60 km/h in een halve seconde (2,3 g).
{
    var (s, ev) = Ride((2, 40, 40, 100, 0.8f, 0), (0.5f, 40, 40, 60, 0f, 0), (3, 0, 0, 55, 0.5f, 0));
    Check(Count(ev, DriftEventKind.ChainLostHit) == 0 && s.Stats.Hits == 0, "hard remmen telt niet als klap");
}

// 13. Finish() schrijft een lopende ketting bij.
{
    var (s, _) = Ride((2, 40, 40, 80, 0.8f, 0));
    Check(s.Stats.TotalPoints == 0, "tijdens de drift nog niets bijgeschreven");
    s.Finish();
    Check(s.Stats.TotalPoints > 0 && s.Stats.ChainsBanked == 1, "Finish schrijft de lopende ketting bij");
}

// 14. Slip-hoek uit telemetrie (AMS2-assen: +x links, +z achteruit).
{
    float Slip(float x, float z) => DriftScorer.ComputeSlipAngleDeg(new TelemetryData { LocalVelocity = new[] { x, 0f, z } });
    Check(MathF.Abs(Slip(5, -20) - 14.04f) < 0.1f, $"glijden naar links = positief: {Slip(5, -20):F2}°");
    Check(MathF.Abs(Slip(-5, -20) + 14.04f) < 0.1f, "glijden naar rechts = negatief");
    Check(MathF.Abs(Slip(0, 20) - 180f) < 0.1f, "achteruit glijden = 180°");
    Check(Slip(1, -1) == 0, "stilstand: geen hoek");
}

// 15. Hoekfactor: piek tussen 35 en 50°, nul onder de start en bij de spingrens.
Check(DriftScorer.AngleFactor(10) == 0 && DriftScorer.AngleFactor(40) == 1 && DriftScorer.AngleFactor(110) == 0
      && DriftScorer.AngleFactor(70) is > 0.7f and < 0.8f, "hoekfactor");

// 15b. Kort voorbij de uiterste hoek en weer terug is GEEN spin.
{
    var (s, ev) = Ride((2, 40, 40, 80, 0.8f, 0), (0.4f, 40, 130, 75, 0.8f, 0),
                       (0.4f, 130, 40, 70, 0.8f, 0), (2, 40, 40, 70, 0.8f, 0), (3, 2, 2, 70, 0.5f, 0));
    s.Finish();
    Check(s.Stats.Spins == 0 && Count(ev, DriftEventKind.ChainLostSpin) == 0,
        $"even 130 graden en terug: geen spin (spins: {s.Stats.Spins})");
    Check(s.Stats.ChainsBanked == 1 && s.Stats.TotalPoints > 0, "de ketting blijft gewoon staan");
}

// 15c. Te lang dwars blijven hangen is wél een spin, ook op snelheid.
{
    var (s, ev) = Ride((2, 40, 40, 80, 0.8f, 0), (0.3f, 40, 150, 75, 0.8f, 0),
                       (2.0f, 150, 150, 70, 0.8f, 0), (2, 0, 0, 60, 0.5f, 0));
    s.Finish();
    Check(s.Stats.Spins == 1 && Count(ev, DriftEventKind.ChainLostSpin) == 1,
        $"langer dan 1,5 s dwars: spin (spins: {s.Stats.Spins})");
}

// 15d. Een hele slag en er met snelheid uit: een 360, en de ketting blijft.
{
    var (s, ev) = Ride((2, 40, 40, 80, 0.8f, 0), (1.2f, 40, 400, 70, 0.8f, 0),
                       (1.5f, 40, 40, 70, 0.8f, 0), (3, 2, 2, 70, 0.5f, 0));
    s.Finish();
    Check(Count(ev, DriftEventKind.Full360) == 1 && s.Stats.Full360s == 1,
        $"hele slag geteld als 360 (360s: {s.Stats.Full360s})");
    Check(s.Stats.Spins == 0 && s.Stats.ChainsLost == 0, "een 360 is geen spin en kost de ketting niet");
    Check(s.Stats.BonusPoints >= 500f, $"360 levert punten op: {s.Stats.BonusPoints:F0}");
    Check(Count(ev, DriftEventKind.AngleTooDeep) == 0, "na een 360 geen 'te veel hoek'");
}

// 15e. Helemaal rond, maar de snelheid is eruit: geen 360 - je moet er mee wegrijden.
{
    var (s, ev) = Ride((2, 40, 40, 80, 0.8f, 0), (1.5f, 40, 400, 30, 0.8f, 0),
                       (2, 40, 40, 25, 0, 0));
    s.Finish();
    Check(Count(ev, DriftEventKind.Full360) == 0 && s.Stats.Full360s == 0,
        $"hele slag op 30 km/h telt niet als 360 (360s: {s.Stats.Full360s})");
    Check(s.Stats.BonusPoints == 0, "en levert dus ook geen bonuspunten op");
}

// 16. Zonder metingen verandert er niets aan de punten.
float plainPoints;
{
    var (s, _) = Ride((3, 40, 40, 80, 0.8f, 0), (3, 2, 2, 80, 0.5f, 0));
    s.Finish();
    plainPoints = s.Stats.TotalPoints;
    Check(s.Stats.BonusPoints == 0 && s.Stats.NearMisses == 0 && float.IsNaN(s.Stats.ClosestWall),
        "game zonder metingen: geen bonus, geen near miss");
}

// 17. Dezelfde drift vlak langs een muur (0,7 m): een kwart erbij.
{
    var (s, _) = RideProx(_ => Wall(0.7f), (3, 40, 40, 80, 0.8f, 0), (3, 2, 2, 80, 0.5f, 0));
    s.Finish();
    float expectedBonus = plainPoints * 0.25f;
    Check(MathF.Abs(s.Stats.BonusPoints - expectedBonus) < 8f,
        $"muur op 0,7 m geeft ~25% bonus: {s.Stats.BonusPoints:F0} (verwacht {expectedBonus:F0})");
    Check(MathF.Abs(s.Stats.TotalPoints - (plainPoints + s.Stats.BonusPoints)) < 1f, "bonus zit in het totaal");
    Check(MathF.Abs(s.Stats.ClosestWall - 0.7f) < 0.01f, "kleinste ruimte tot de muur onthouden");
    Check(s.Stats.NearMisses == 0, "0,7 m is krap maar nog geen near miss");
}

// 18. Rakelings langs de muur en er weer vandaan: een near miss met eigen punten.
{
    var (s, ev) = RideProx(t => Wall(t < 1.5f ? 5f : t < 2f ? 0.3f : 3f),
        (4, 40, 40, 80, 0.8f, 0), (3, 2, 2, 80, 0.5f, 0));
    s.Finish();
    var miss = ev.FirstOrDefault(e => e.Kind == DriftEventKind.NearMiss);
    Check(s.Stats.NearMisses == 1 && Count(ev, DriftEventKind.NearMiss) == 1, "één near miss geteld");
    Check(MathF.Abs(miss.Value - 0.3f) < 0.01f, $"krapste punt onthouden: {miss.Value:F2} m");
    Check(s.Stats.BonusPoints > 100f, $"near miss levert punten op: {s.Stats.BonusPoints:F0}");
}

// 19. Te langzaam langs de muur: geen near miss (30 km/h).
{
    var (s, ev) = RideProx(t => Wall(t < 1.5f ? 5f : t < 2f ? 0.3f : 3f),
        (4, 40, 40, 30, 0.8f, 0), (3, 2, 2, 30, 0.5f, 0));
    s.Finish();
    Check(s.Stats.NearMisses == 0 && Count(ev, DriftEventKind.NearMiss) == 0, "onder 40 km/h telt het niet als near miss");
}

// 20. Near miss die tegen de muur eindigt is geen near miss.
{
    // 0,4 s vlak langs de muur (de near miss loopt), dan de klap, dan rechtuit.
    var (s, ev) = RideProx(t => Wall(t < 1.5f ? 5f : t < 2.1f ? 0.3f : 3f),
        (1.5f, 40, 40, 80, 0.8f, 0), (0.4f, 40, 40, 80, 0.8f, 0),
        (0.2f, 40, 40, 80, 0.8f, 1200), (3, 0, 0, 80, 0.5f, 1200));
    s.Finish();
    Check(Count(ev, DriftEventKind.ChainLostHit) == 0, "de tik zonder snelheidsverlies kost de ketting niet (0.8.4)");
    Check(s.Stats.NearMisses == 0 && Count(ev, DriftEventKind.NearMiss) == 0, "geraakt is niet gemist");
}

// 20b. Afstand 0,00 m (de muur geraakt zonder harde klap, 8 oktober in AC en BeamNG): geen near miss.
{
    var (s, ev) = RideProx(t => Wall(t < 1.5f ? 5f : t < 2f ? 0f : 3f),
        (4, 40, 40, 80, 0.8f, 0), (3, 2, 2, 80, 0.5f, 0));
    s.Finish();
    Check(s.Stats.NearMisses == 0 && Count(ev, DriftEventKind.NearMiss) == 0, "0,00 m is de muur geraakt, geen near miss");
}

// 21. Tandem: dicht op een auto die zelf ook dwars staat.
{
    var (s, ev) = RideProx(_ => Other(2f), (4, 40, 40, 80, 0.8f, 0), (3, 2, 2, 80, 0.5f, 0));
    s.Finish();
    Check(Count(ev, DriftEventKind.Tandem) == 1, "tandem één keer gemeld");
    Check(s.Stats.TandemSeconds > 3f && MathF.Abs(s.Stats.ClosestTandemGap - 2f) < 0.01f,
        $"tandemtijd {s.Stats.TandemSeconds:F1} s, krapste {s.Stats.ClosestTandemGap:F1} m");
    // 0,6 × (8 - 2) / (8 - 1) = 0,514 erbij.
    Check(MathF.Abs(s.Stats.BonusPoints - (s.Stats.TotalPoints - s.Stats.BonusPoints) * 0.514f) < 12f,
        $"tandembonus ~51%: {s.Stats.BonusPoints:F0} op {s.Stats.TotalPoints - s.Stats.BonusPoints:F0}");
}

// 22. Achter iemand aan die gewoon rechtdoor rijdt is geen tandem.
{
    var (s, ev) = RideProx(_ => Other(2f, slipDeg: 2f), (4, 40, 40, 80, 0.8f, 0), (3, 2, 2, 80, 0.5f, 0));
    s.Finish();
    Check(Count(ev, DriftEventKind.Tandem) == 0 && s.Stats.TandemSeconds == 0 && s.Stats.BonusPoints == 0,
        "andere auto staat niet dwars: geen tandem, geen bonus");
}

// 23. Te ver weg (10 m) is ook geen tandem.
{
    var (s, ev) = RideProx(_ => Other(10f), (4, 40, 40, 80, 0.8f, 0), (3, 2, 2, 80, 0.5f, 0));
    s.Finish();
    Check(Count(ev, DriftEventKind.Tandem) == 0 && s.Stats.BonusPoints == 0, "op 10 m telt het niet");
}

// ─── schade per onderdeel (BeamNG, PCB3) ─────────────────────────────────
// Een rit met schade: damage(t) geeft per seconde sinds het begin de schade op dat moment.
(DriftScorer Scorer, List<DriftEvent> Events) RideDamage(Func<float, VehicleDamage> damage,
    params (float Seconds, float From, float To, float Kmh, float Throttle, float Collision)[] parts)
{
    var scorer = new DriftScorer();
    var events = new List<DriftEvent>();
    scorer.Event += (_, e) => events.Add(e);
    float previousKmh = parts.Length > 0 ? parts[0].Kmh : 0f;
    float elapsed = 0f;
    foreach (var p in parts)
    {
        int steps = (int)MathF.Round(p.Seconds / Dt);
        for (int i = 0; i < steps; i++)
        {
            float progress = steps == 1 ? 1 : i / (float)(steps - 1);
            float angle = Wrap(p.From + (p.To - p.From) * progress);
            float kmh = previousKmh + (p.Kmh - previousKmh) * progress;
            scorer.Update(Dt, angle, kmh, p.Throttle, p.Collision, DriftProximity.None, damage(elapsed));
            elapsed += Dt;
        }
        previousKmh = p.Kmh;
    }
    return (scorer, events);
}
VehicleDamage Dmg(float destruction = 0, int lost = 0, float align = 0, int flat = 0, int broken = 0) =>
    new(destruction, 0, lost, lost > 0 ? "Front Bumper" : "", align, align > 0 ? 1 : 0, broken, flat);

// 24. Bumper eraf tijdens de ketting: veel punten, en de klap kost de ketting niet.
{
    var (s, ev) = RideDamage(t => t < 1.5f ? Dmg() : Dmg(0.04f, 1),
        (1.5f, 40, 40, 80, 0.8f, 0), (0.05f, 40, 40, 78, 0.8f, 900), (2, 40, 40, 78, 0.8f, 900), (3, 2, 2, 78, 0.5f, 900));
    s.Finish();
    var lost = ev.FirstOrDefault(e => e.Kind == DriftEventKind.PartLost);
    Check(Count(ev, DriftEventKind.PartLost) == 1 && s.Stats.PartsLost == 1 && lost.Text == "Front Bumper",
        $"bumper eraf gemeld met naam (delen: {s.Stats.PartsLost})");
    Check(Count(ev, DriftEventKind.ChainLostHit) == 0 && s.Stats.ChainsBanked == 1, "de klap met de bumper kost de ketting niet");
    Check(s.Stats.DamagePoints >= DriftScorer.PartLostPoints && s.Stats.BonusPoints >= s.Stats.DamagePoints,
        $"bumper levert veel op: {s.Stats.DamagePoints:F0} (in de bonus: {s.Stats.BonusPoints:F0})");
    Check(s.Stats.Hits == 1 && Count(ev, DriftEventKind.Contact) == 1, "de klap telt wel als klap en als overleefd contact");
    Check(s.Stats.CleanTouches == 1 && s.Stats.BonusPoints >= s.Stats.DamagePoints + DriftScorer.CleanTouchPoints,
        $"bumper eraf en doorgedrift: stijlpunten bovenop het deel (bonus {s.Stats.BonusPoints:F0})");
}

// 25. Wiel uit het lood (ophanging geraakt): crash, ketting kwijt.
{
    var (s, ev) = RideDamage(t => t < 1.5f ? Dmg() : Dmg(0.05f, 0, 0.25f),
        (1.5f, 40, 40, 80, 0.8f, 0), (0.05f, 40, 40, 78, 0.8f, 900), (2, 40, 40, 70, 0.8f, 900), (3, 2, 2, 70, 0.5f, 900));
    s.Finish();
    Check(Count(ev, DriftEventKind.ChainLostCrash) == 1 && s.Stats.Crashes == 1, $"ophanging geraakt: crash (crashes: {s.Stats.Crashes})");
    Check(s.Stats.ChainsLost == 1 && Count(ev, DriftEventKind.ChainLostHit) == 0, "als crash gemeld, niet als gewone klap");
}

// 26. Lekke band tijdens de ketting: ook een crash.
{
    var (s, ev) = RideDamage(t => t < 1.5f ? Dmg() : Dmg(0, 0, 0, flat: 1),
        (3, 40, 40, 80, 0.8f, 0), (3, 2, 2, 80, 0.5f, 0));
    s.Finish();
    Check(Count(ev, DriftEventKind.ChainLostCrash) == 1, "lekke band: crash");
}

// 27. Schade van voor de ketting telt niet: scheef wiel al bij de start, ketting gewoon verzilverd.
{
    var (s, ev) = RideDamage(_ => Dmg(0.1f, 2, 0.5f, flat: 1),
        (3, 40, 40, 80, 0.8f, 0), (3, 2, 2, 80, 0.5f, 0));
    s.Finish();
    Check(s.Stats.Crashes == 0 && s.Stats.ChainsBanked == 1 && s.Stats.PartsLost == 0,
        "oude schade: geen crash, geen verloren delen, ketting verzilverd");
}

// 28. Harde klap met schadegegevens (90 -> 30 km/h): toch kwijt, ook zonder kapotte wielen.
{
    var scorer = new DriftScorer();
    var events = new List<DriftEvent>();
    scorer.Event += (_, e) => events.Add(e);
    for (int i = 0; i < 60; i++) scorer.Update(Dt, 40, 90, 0.8f, 0, DriftProximity.None, Dmg());
    scorer.Update(Dt, 40, 30, 0f, 900, DriftProximity.None, Dmg(0.08f));
    for (int i = 0; i < 20; i++) scorer.Update(Dt, 2, 30, 0f, 900, DriftProximity.None, Dmg(0.08f));
    scorer.Finish();
    Check(Count(events, DriftEventKind.ChainLostHit) == 1 && scorer.Stats.TotalPoints == 0 && scorer.Stats.ChainsLost == 1,
        $"40+ km/h eraf: ketting kwijt (verloren: {scorer.Stats.ChainsLost}, punten: {scorer.Stats.TotalPoints:F0})");
}

// 29. Tik tegen de muur (80 -> 76) met schadegegevens: ketting blijft, beetje schadepunten.
{
    var (s, ev) = RideDamage(t => t < 1.5f ? Dmg() : Dmg(0.02f),
        (1.5f, 40, 40, 80, 0.8f, 0), (0.05f, 40, 40, 76, 0.8f, 700), (2, 40, 40, 76, 0.8f, 700), (3, 2, 2, 76, 0.5f, 700));
    s.Finish();
    Check(s.Stats.ChainsBanked == 1 && s.Stats.ChainsLost == 0 && Count(ev, DriftEventKind.Contact) == 1,
        "tik tegen de muur: ketting overleeft");
    Check(s.Stats.DamagePoints is > 50f and < 1000f, $"nieuwe plaatschade levert een beetje op: {s.Stats.DamagePoints:F0}");
}

// 30. Na een reset in het spel (schade weer nul) geen negatieve punten en geen valse crash.
{
    var (s, ev) = RideDamage(t => t < 1f ? Dmg(0.3f, 3, 0.4f) : Dmg(),
        (1, 0, 0, 0, 0, 0), (3, 40, 40, 80, 0.8f, 0), (3, 2, 2, 80, 0.5f, 0));
    s.Finish();
    Check(s.Stats.Crashes == 0 && s.Stats.DamagePoints == 0 && s.Stats.ChainsBanked == 1, "reparatie: geen crash, geen schadepunten");
}

// 31. Bumper eraf en daarna een crash in dezelfde ketting: de bumperpunten gaan mee met de ketting.
{
    var (s, ev) = RideDamage(t => t < 1.5f ? Dmg() : t < 2.5f ? Dmg(0.04f, 1) : Dmg(0.06f, 1, 0.25f),
        (1.5f, 40, 40, 80, 0.8f, 0), (0.05f, 40, 40, 78, 0.8f, 900), (1.5f, 40, 40, 78, 0.8f, 900), (3, 2, 2, 70, 0.5f, 900));
    s.Finish();
    Check(Count(ev, DriftEventKind.PartLost) == 1 && Count(ev, DriftEventKind.ChainLostCrash) == 1, "bumper eraf, daarna crash");
    // Na de crash drift de auto nog door: een nieuwe ketting, zonder nieuwe schade, dus zonder bonus.
    Check(s.Stats.ChainsLost == 1 && s.Stats.BonusPoints == 0 && s.Stats.DamagePoints == 0 && s.Stats.PartsLost == 0,
        $"verloren ketting: ook geen bonus of schadepunten (bonus {s.Stats.BonusPoints:F0}, schade {s.Stats.DamagePoints:F0}, delen {s.Stats.PartsLost})");
}

// 32. Klap bij rechtdoor rijden (geen ketting): niets te beoordelen, geen "contact overleefd".
{
    var (s, ev) = RideDamage(t => t < 1f ? Dmg() : Dmg(0.02f),
        (1, 0, 0, 80, 0.8f, 0), (0.05f, 0, 0, 76, 0.8f, 900), (2, 0, 0, 76, 0.8f, 900));
    s.Finish();
    Check(Count(ev, DriftEventKind.Contact) == 0 && s.Stats.ChainsLost == 0 && s.Stats.TotalPoints == 0,
        "klap zonder ketting: geen contact-melding");
}

Console.WriteLine(failures == 0 ? "ALLES GOED" : $"{failures} MISLUKT");
return failures == 0 ? 0 : 1;
