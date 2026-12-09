using static PitCrewSharp.Core.Setup.SetupParam;

namespace PitCrewSharp.Core.Setup;

/// <summary>Hoeveel downforce een baan vraagt.</summary>
public enum DownforceNeed { Low, Medium, High }

/// <summary>
/// Van stintdata naar setupwijzigingen, voor precies deze auto.
///
/// Elk symptoom heeft een rij oplossingen in de volgorde waarin een engineer
/// ze zou proberen; Carlo kiest de eerste die de auto heeft. Heeft de auto
/// er geen, dan staat het symptoom bij "niet verstelbaar" (dan is het
/// rijstijl, en dat is Jacks terrein).
///
/// De volgorde hangt af van baan en weer: op een baan voor weinig downforce
/// los je balans liever mechanisch op (vleugel kost topsnelheid), in snelle
/// bochten liever met de vleugels; in de regen zachter, hoger, meer vleugel
/// en meer TC.
/// </summary>
public static class SetupAdvisor
{
    private static readonly (string Name, DownforceNeed Need)[] KnownTracks =
    {
        ("monza", DownforceNeed.Low), ("le mans", DownforceNeed.Low), ("lemans", DownforceNeed.Low),
        ("sarthe", DownforceNeed.Low), ("daytona", DownforceNeed.Low), ("indianapolis", DownforceNeed.Low),
        ("talladega", DownforceNeed.Low), ("baku", DownforceNeed.Low), ("jeddah", DownforceNeed.Low),
        ("monaco", DownforceNeed.High), ("azure", DownforceNeed.High), ("hungaroring", DownforceNeed.High),
        ("long beach", DownforceNeed.High), ("longbeach", DownforceNeed.High), ("brands", DownforceNeed.High),
        ("adelaide", DownforceNeed.High), ("kyalami", DownforceNeed.High), ("zandvoort", DownforceNeed.High),
    };

    public static DownforceNeed TrackNeed(string track, StintData d)
    {
        var t = (track ?? "").ToLowerInvariant();
        foreach (var (name, need) in KnownTracks)
            if (t.Contains(name)) return need;
        if (d.Seconds < 60) return DownforceNeed.Medium;
        return d.FullThrottleFraction switch
        {
            > 0.62f => DownforceNeed.Low,
            < 0.42f => DownforceNeed.High,
            _ => DownforceNeed.Medium,
        };
    }

    private sealed record Finding(Symptom Why, Axle Axle, float Evidence, int Severity,
                                  (SetupParam P, Axle A, Adjust D)[] Remedies, bool AllRemedies = false)
    {
        public IReadOnlyList<float> Spots { get; init; } = Array.Empty<float>();
    }

    /// <param name="tried">Wijzigingen die al in de auto zitten (eerder aangeraden en gedaan): dan de volgende oplossing.</param>
    public static SetupAdvice Analyse(StintData d, CarSetupProfile car, string track, bool wetNow,
        IReadOnlyCollection<(SetupParam P, Axle A)>? tried = null)
    {
        bool wet = wetNow || d.RainAvg > 0.15f;
        var advice = new SetupAdvice
        {
            Wet = wet,
            Laps = d.Laps,
            Enough = d.Seconds >= 60f && d.Laps >= 1,
            CarDescription = car.Source,
        };
        if (!advice.Enough) return advice;

        var need = TrackNeed(track, d);
        var findings = new List<Finding>();

        Tyres(d, findings);
        Brakes(d, car.Brakes, findings);
        Balance(d, need, findings);
        Chassis(d, findings);
        Engine(d, findings);
        if (wet)
            findings.Add(new Finding(Symptom.WetConditions, Axle.Both, d.RainAvg, 2, new[]
            {
                (AntiRollBar, Axle.Both, Adjust.Down), (RideHeight, Axle.Both, Adjust.Up),
                (RearWing, Axle.Rear, Adjust.Up), (TractionControl, Axle.Both, Adjust.Up), (Abs, Axle.Both, Adjust.Up),
            }, AllRemedies: true));

        // Belangrijkste eerst; per knop maar één richting.
        foreach (var f in findings.OrderByDescending(f => f.Severity))
        {
            var picks = f.Remedies.Where(r => car.Has(r.P) && tried?.Contains((r.P, r.A)) != true).ToList();
            // Past a limit (the garage's lowest step, or what the driver told Carlo) is no advice: left out, and not called
            // "not adjustable" either
            bool atLimit = picks.RemoveAll(r => car.Blocked(r.P, r.A, r.D)) > 0;
            if (picks.Count == 0) { if (!atLimit) advice.NotAdjustable.Add(f.Why); continue; }
            foreach (var r in f.AllRemedies ? picks.Take(3) : picks.Take(1))
            {
                if (advice.Changes.Any(c => c.Param == r.P && (c.Axle == r.A || c.Axle == Axle.Both || r.A == Axle.Both)))
                    continue;
                car.Advised(r.P, r.A, r.D);
                advice.Changes.Add(new SetupChange(r.P, r.A, r.D, f.Why, f.Evidence, f.Severity)
                {
                    Current = car.CurrentValue(r.P, r.A),
                    Verified = car.IsVerified(r.P, r.A),
                    Spots = f.Spots,
                });
            }
        }

        AddChecks(d, findings, advice);
        return advice;
    }

    /// <summary>
    /// Wat er nagekeken is en goed is, met de cijfers: de banden (spanning en camber uit de temperatuur over het loopvlak),
    /// de remmen, de balans. Zo hoort de coureur dat Carlo er wel naar keek.
    /// </summary>
    private static void AddChecks(StintData d, List<Finding> findings, SetupAdvice advice)
    {
        bool Seen(params Symptom[] s) => findings.Any(f => s.Contains(f.Why));

        if (d.HasTyres && !d.FlatTread && !Seen(Symptom.PressureHigh, Symptom.PressureLow, Symptom.CamberTooMuch, Symptom.CamberTooLittle))
        {
            float centre = 0, lo = float.MaxValue, hi = float.MinValue;
            for (int w = 0; w < 4; w++)
            {
                centre += d.Centre(w) / 4;
                lo = MathF.Min(lo, MathF.Min(d.Inner(w), d.Outer(w)));
                hi = MathF.Max(hi, MathF.Max(d.Inner(w), d.Outer(w)));
            }
            // Alleen in het werkgebied van een slick: koude banden (59 graden in een LMU-stint) zijn niet "goed".
            if (centre is >= 70f and <= 115f) advice.Checks.Add(new SetupCheck(CheckArea.Tyres, centre, lo, hi));
        }
        if (d.BrakeLaps >= 2 && !Seen(Symptom.BrakesHot, Symptom.BrakesCold, Symptom.FrontLocking, Symptom.RearLocking))
        {
            float front = (d.BrakePeak(0) + d.BrakePeak(1)) / 2, rear = (d.BrakePeak(2) + d.BrakePeak(3)) / 2;
            if (front > 50) advice.Checks.Add(new SetupCheck(CheckArea.Brakes, front, rear));
        }
        float cornering = d.CornerSeconds(CornerPart.Entry) + d.CornerSeconds(CornerPart.Mid) + d.CornerSeconds(CornerPart.Exit);
        if (cornering > 30 && !Seen(Symptom.EntryOversteer, Symptom.MidOversteer, Symptom.ExitOversteer, Symptom.Understeer,
                                    Symptom.RearHotter, Symptom.ExitWheelspin))
            advice.Checks.Add(new SetupCheck(CheckArea.Balance));
    }

    /// <summary>Spanning (midden tegen de randen) en camber (binnen tegen buiten), per as.</summary>
    private static void Tyres(StintData d, List<Finding> f)
    {
        if (!d.HasTyres || d.FlatTread) return;
        foreach (var (axle, a, b) in new[] { (Axle.Front, 0, 1), (Axle.Rear, 2, 3) })
        {
            float centre = (d.Centre(a) + d.Centre(b)) / 2;
            float edges = (d.Inner(a) + d.Outer(a) + d.Inner(b) + d.Outer(b)) / 4;
            float delta = centre - edges;
            if (centre > 10 && edges > 10)
            {
                if (delta > 5) f.Add(new(Symptom.PressureHigh, axle, delta, delta > 8 ? 2 : 1, new[] { (TyrePressure, axle, Adjust.Down) }));
                else if (delta < -5) f.Add(new(Symptom.PressureLow, axle, -delta, delta < -8 ? 2 : 1, new[] { (TyrePressure, axle, Adjust.Up) }));
            }

            float camber = (d.Inner(a) - d.Outer(a) + d.Inner(b) - d.Outer(b)) / 2;
            if (d.Inner(a) > 10)
            {
                if (camber > 12) f.Add(new(Symptom.CamberTooMuch, axle, camber, camber > 18 ? 2 : 1, new[] { (Camber, axle, Adjust.Down) }));
                else if (camber < 2) f.Add(new(Symptom.CamberTooLittle, axle, camber, camber < -3 ? 2 : 1, new[] { (Camber, axle, Adjust.Up) }));
            }
        }
    }

    /// <summary>Blokkeren, doorslippen en remtemperaturen.</summary>
    private static void Brakes(StintData d, BrakeWindow w, List<Finding> f)
    {
        if (d.WheelSpeedsKnown && d.BrakingSeconds > 10)
        {
            float front = d.FrontLockSeconds / d.BrakingSeconds;
            float rear = d.RearLockSeconds / d.BrakingSeconds;
            if (front > 0.05f && front > rear * 1.5f)
                f.Add(new(Symptom.FrontLocking, Axle.Front, front * 100, front > 0.10f ? 3 : 2, new[]
                {
                    (BrakeBias, Axle.Both, Adjust.Down), (Abs, Axle.Both, Adjust.Up), (BrakePressure, Axle.Both, Adjust.Down),
                }));
            else if (rear > 0.04f && rear > front * 1.5f)
                f.Add(new(Symptom.RearLocking, Axle.Rear, rear * 100, rear > 0.08f ? 3 : 2, new[]
                {
                    (BrakeBias, Axle.Both, Adjust.Up), (EngineBraking, Axle.Both, Adjust.Down),
                    (DiffCoast, Axle.Both, Adjust.Up), (Abs, Axle.Both, Adjust.Up),
                }));
        }

        if (d.WheelSpeedsKnown && d.PowerSeconds > 20)
        {
            float spin = d.WheelspinSeconds / d.PowerSeconds;
            if (spin > 0.05f)
                f.Add(new(Symptom.ExitWheelspin, Axle.Rear, spin * 100, spin > 0.10f ? 3 : 2, new[]
                {
                    (TractionControl, Axle.Both, Adjust.Up), (AntiRollBar, Axle.Rear, Adjust.Down),
                    (Springs, Axle.Rear, Adjust.Down), (RearWing, Axle.Rear, Adjust.Up),
                }));
        }

        if (d.BrakeLaps >= 2)
        {
            float front = (d.BrakePeak(0) + d.BrakePeak(1)) / 2;
            float rear = (d.BrakePeak(2) + d.BrakePeak(3)) / 2;
            if (front > w.Hot) f.Add(new(Symptom.BrakesHot, Axle.Front, front, front > w.Danger ? 2 : 1, new[] { (BrakeDucts, Axle.Front, Adjust.Up) }));
            if (rear > w.RearHot) f.Add(new(Symptom.BrakesHot, Axle.Rear, rear, rear > w.Danger - 50f ? 2 : 1, new[] { (BrakeDucts, Axle.Rear, Adjust.Up) }));
            if (front > 0 && front < w.Cold && rear < w.Cold - 50f)
                f.Add(new(Symptom.BrakesCold, Axle.Both, front, 1, new[] { (BrakeDucts, Axle.Both, Adjust.Down) }));
        }
    }

    /// <summary>Over- en onderstuur, per deel van de bocht.</summary>
    private static void Balance(StintData d, DownforceNeed need, List<Finding> f)
    {
        bool aeroTrack = need == DownforceNeed.High || d.FastCornerShare > 0.5f;

        float entry = d.CountersteerShare(CornerPart.Entry);
        float mid = d.CountersteerShare(CornerPart.Mid);
        float exit = d.CountersteerShare(CornerPart.Exit);

        if (entry > 0.03f && d.CornerSeconds(CornerPart.Entry) > 10)
            f.Add(new(Symptom.EntryOversteer, Axle.Rear, entry * 100, entry > 0.07f ? 2 : 1, new[]
            {
                (BrakeBias, Axle.Both, Adjust.Up), (DiffCoast, Axle.Both, Adjust.Up),
                (EngineBraking, Axle.Both, Adjust.Down), (AntiRollBar, Axle.Rear, Adjust.Down),
            }));

        if (mid > 0.03f && d.CornerSeconds(CornerPart.Mid) > 10)
        {
            bool fast = d.CountersteerShare(CornerPart.Mid, fast: true) > d.CountersteerShare(CornerPart.Mid, fast: false) * 1.5f;
            var mech = new[] { (AntiRollBar, Axle.Rear, Adjust.Down), (AntiRollBar, Axle.Front, Adjust.Up), (Springs, Axle.Rear, Adjust.Down) };
            var aero = new[] { (RearWing, Axle.Rear, Adjust.Up) };
            f.Add(new(Symptom.MidOversteer, Axle.Rear, mid * 100, mid > 0.07f ? 2 : 1,
                      fast ? aero.Concat(mech).ToArray() : mech.Concat(aero).ToArray()));
        }

        if (exit > 0.03f && d.CornerSeconds(CornerPart.Exit) > 10)
            f.Add(new(Symptom.ExitOversteer, Axle.Rear, exit * 100, exit > 0.07f ? 2 : 1, new[]
            {
                (TractionControl, Axle.Both, Adjust.Up), (DiffPower, Axle.Both, Adjust.Down),
                (AntiRollBar, Axle.Rear, Adjust.Down), (RearWing, Axle.Rear, Adjust.Up),
            }));

        // Voor tegen achter: de as die harder werkt wordt warmer.
        if (!d.HasTyres) return;
        float front = (d.TyreAvg(0) + d.TyreAvg(1)) / 2;
        float rear = (d.TyreAvg(2) + d.TyreAvg(3)) / 2;
        // 6 degrees, not 10: the 963 at Laguna Seca ran its rears 7-8 hotter (105-108) and spun on them (2 October).
        if (front - rear > 6 && mid < 0.02f)
        {
            var mech = new[] { (AntiRollBar, Axle.Front, Adjust.Down), (AntiRollBar, Axle.Rear, Adjust.Up), (Springs, Axle.Front, Adjust.Down) };
            var aero = new[] { (FrontWing, Axle.Front, Adjust.Up), (RearWing, Axle.Rear, Adjust.Down) };
            f.Add(new(Symptom.Understeer, Axle.Front, front - rear, front - rear > 14 ? 2 : 1,
                      aeroTrack ? aero.Concat(mech).ToArray() : mech.Concat(aero).ToArray()));
        }
        else if (rear - front > 6 && mid < 0.03f && exit < 0.03f)
        {
            f.Add(new(Symptom.RearHotter, Axle.Rear, rear - front, 1, new[]
            {
                (AntiRollBar, Axle.Rear, Adjust.Down), (RearWing, Axle.Rear, Adjust.Up),
            }));
        }
    }

    /// <summary>
    /// Rijhoogte: op de bodem. Op één of twee plekken (een compressie als Eau Rouge, een kerb) is het een kwestie van de
    /// laatste centimeters veerweg: een packer of stuggere veren, en de rest van de baan houdt zijn rijhoogte (die kost
    /// downforce en balans). Overal, of op de rechte stukken: dan is de auto te laag en gaat de rijhoogte omhoog.
    /// </summary>
    private static void Chassis(StintData d, List<Finding> f)
    {
        if (d.Seconds <= 0) return;
        foreach (var (axle, low) in new[] { (Axle.Front, d.FrontLowSeconds), (Axle.Rear, d.RearLowSeconds) })
        {
            float share = low / d.Seconds;
            if (share <= 0.005f) continue;
            // Op een of twee plekken: het grootste deel van de tijd op de bodem valt in de twee ergste plekken.
            var spots = d.LowSpotTimes(axle);
            float total = spots.Sum(x => x.Seconds);
            bool local = spots.Count > 0 && spots.Take(2).Sum(x => x.Seconds) >= 0.75f * total;
            var remedies = local
                ? new[] { (Packers, axle, Adjust.Up), (Springs, axle, Adjust.Up), (RideHeight, axle, Adjust.Up) }
                : new[] { (RideHeight, axle, Adjust.Up), (Springs, axle, Adjust.Up), (Packers, axle, Adjust.Up) };
            f.Add(new(Symptom.Bottoming, axle, share * 100, share > 0.02f ? 2 : 1, remedies) { Spots = spots.Take(3).Select(x => x.Center).ToList() });
        }
    }

    /// <summary>Koeling en versnellingen.</summary>
    private static void Engine(StintData d, List<Finding> f)
    {
        if (d.WaterMax > 112) f.Add(new(Symptom.EngineHot, Axle.Both, d.WaterMax, 2, new[] { (Radiator, Axle.Both, Adjust.Up) }));
        else if (d.WaterMax is > 1 and < 85 && d.WaterAvg < 72 && d.Seconds > 120)
            f.Add(new(Symptom.EngineCold, Axle.Both, d.WaterAvg, 1, new[] { (Radiator, Axle.Both, Adjust.Down) }));

        if (d.NumGears <= 0 || d.Laps < 1) return;
        float limiterPerLap = d.LimiterTopGearSeconds / d.Laps;
        if (limiterPerLap > 1.0f)
            f.Add(new(Symptom.OnLimiter, Axle.Both, limiterPerLap, 1, new[] { (FinalDrive, Axle.Both, Adjust.Up), (GearRatios, Axle.Both, Adjust.Up) }));
        else if (d.Laps >= 2 && d.TopGearUsed < d.NumGears)
            f.Add(new(Symptom.TopGearUnused, Axle.Both, d.TopGearUsed, 1, new[] { (FinalDrive, Axle.Both, Adjust.Down), (GearRatios, Axle.Both, Adjust.Down) }));
        else if (d.Laps >= 2 && d.TopGearMaxRpmFraction < 0.88f)
            f.Add(new(Symptom.TopGearLong, Axle.Both, d.TopGearMaxRpmFraction * 100, 1, new[] { (GearRatios, Axle.Both, Adjust.Down), (FinalDrive, Axle.Both, Adjust.Down) }));
    }
}
