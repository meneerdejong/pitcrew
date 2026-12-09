using System.Globalization;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Recording;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Core.Strategy;
using PitCrewSharp.Services;

namespace AcEvoProbe;

/// <summary>
/// A recording through PitCrew's reader and on into the real CoachingEngine, the way the app drives it (MainWindow.OnTelemetryTick
/// and HandleSession): Max first, a new session when the kind of session changes, Carlo's measurement of the weekend carried
/// into the next session, the lap verdicts of LapTracker, then every coach. On the game's clock, so the pauses between lines
/// are as they would be live. What each coach says is printed with the session, the lap, the place and the fuel.
///
///   coaches a.bin b.bin [--lang en] [--no-history] [--laps N] [--from S] [--to S] [--max-log] [--awareness] [--carlo-log] [--jack-log] [--tyres]
///
/// --no-history: Carlo starts every session without what he measured earlier that weekend; --laps N: a race plan of N laps
/// (the app's own plan; without it Carlo takes the game's lap count); --from/--to: print only that part (seconds on the
/// replay clock); --max-log: every spotter call with its geometry (OnSpotter), --awareness: RaceAwareness and car health,
/// --carlo-log / --jack-log: Carlo's or Jack's reasoning (what they write to sync.log), --tyres: the tread temperatures across each tyre per session.
/// Jack's corner map is carried from one session to the next as the app saves and loads it.
///
/// Some of the engine's own pauses run on the wall clock (DateTime.Now): those hold for the whole replay, so a few repeated
/// warnings (brakes, tyres, lockups) come once here where the app could say them again after a minute.
/// </summary>
public static class Coaches
{
    private static readonly DateTime Epoch = new(2026, 10, 22, 20, 0, 0);

    public static int Run(string[] args, Func<string, IEnumerable<(double Time, byte[][] Blocks)>> frames)
    {
        string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var files = args.Where(a => a.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)).ToList();
        string lang = Arg("--lang") ?? "en";
        bool history = !args.Contains("--no-history");
        double from = double.TryParse(Arg("--from"), CultureInfo.InvariantCulture, out var f) ? f : double.NegativeInfinity;
        double to = double.TryParse(Arg("--to"), CultureInfo.InvariantCulture, out var tt) ? tt : double.PositiveInfinity;

        // Carlo's log goes to sync.log: here into a folder of its own, not the app's
        string logDir = Path.Combine(Path.GetTempPath(), "acevo-coaches-" + Environment.ProcessId);
        Directory.CreateDirectory(logDir);
        Environment.SetEnvironmentVariable(AppLog.FolderVariable, logDir);

        PitCrewSharp.Services.Localization.LocalizationService.Instance.SetLanguage(lang);
        var responses = new ResponseManager();
        responses.SetLanguage(lang);
        var engine = new CoachingEngine(responses, new TtsService()) { TtsEnabled = true };
        engine.InitCornerCoach(new CornerCoachPhrases(responses), new CuePlayer());
        double clock = 0;
        DateTime Now() => Epoch.AddSeconds(clock);
        engine.CornerClock = () => (float)clock;
        engine.SpeechClock = Now;
        engine.Commentary.Clock = Now;
        var tracker = new ParticipantTracker { Clock = Now };
        engine.SetParticipantTracker(tracker);
        var plan = new RacePlan { Source = "acevo-probe" };
        if (int.TryParse(Arg("--laps"), out var planLaps)) { plan.LengthKind = RaceLength.Laps; plan.Laps = planLaps; }
        engine.SetRacePlan(plan);

        EngineerHistory? weekend = null;
        engine.OnCarloMeasurement += (_, h) => weekend = h;

        TelemetryData? now = null;
        int session = -1;
        var said = new List<(int Session, string Persona, string Text)>();
        void Print(string who, string text)
        {
            if (clock < from || clock > to) return;
            var t = now;
            string where = t == null ? "" : $"S{session} {t.SessionState,-8} lap {t.CurrentLap,2} {(t.TrackLength > 0 ? t.LapDistance / t.TrackLength * 100 : 0),3:F0}%"
                                          + $"  P{t.Position}/{t.NumParticipants}  {t.FuelLiters,5:F1} l  {t.PitMode,-17}";
            Console.WriteLine($"{clock,7:F1}s {where} [{who}] {text}");
        }
        engine.OnCoachMessage += (_, e) => { said.Add((session, e.Persona, e.Message)); Print(e.Persona, e.Message); };
        if (args.Contains("--max-log")) engine.OnSpotter += s => Print("max-log", s);
        if (args.Contains("--awareness")) engine.OnAwareness += a => Print("awareness", a);
        // Jack's corner map: the app saves a finished one and loads it at the next session on the track (LoadCornerCoachDataAsync)
        PitCrewSharp.Core.Coaching.TrackCornerMap? savedMap = null;
        engine.OnCornerMapReady += (_, map) =>
        {
            if (!map.Provisional) savedMap = map;
            Print("jack", $"corner map ready: {map.Turns.Count} turns{(map.Provisional ? ", provisional" : "")}");
        };

        var state = new AcEvoSharedMemoryReader.EvoState();
        var lapTracker = new LapTracker();
        bool active = false, startInMenu = false;
        int kind = 0, lastLap = 0, sessions = 0;
        double kindChangeSince = double.NaN;
        float maxLapDistance = 0, bestLap = 0;
        long lastPhysics = -1;
        double offset = 0;
        var maxCalls = new Dictionary<string, int>();
        engine.OnSpotter += s =>
        {
            var trigger = s.Split(' ', 3)[1].TrimEnd(':');
            maxCalls[trigger] = maxCalls.GetValueOrDefault(trigger) + 1;
        };

        // --tyres: the tread across each tyre at speed per session (inner, centre, outer as Carlo's StintData takes them)
        var tread = new double[4, 3];
        int treadFrames = 0;
        void End(string why)
        {
            if (!active) return;
            active = false;
            kind = 0;
            Print("session", $"ended ({why})");
            if (args.Contains("--tyres") && treadFrames > 0)
            {
                string[] wheels = { "FL", "FR", "RL", "RR" };
                Print("tyres", $"{treadFrames} frames above 100 km/h, inner / centre / outer: " + string.Join(", ", Enumerable.Range(0, 4)
                    .Select(w => $"{wheels[w]} {tread[w, 0] / treadFrames:F1} / {tread[w, 1] / treadFrames:F1} / {tread[w, 2] / treadFrames:F1}")));
            }
            Array.Clear(tread);
            treadFrames = 0;
        }

        foreach (var file in files)
        {
            bool firstOfFile = true;
            foreach (var (time, b) in frames(file))
            {
                // Files of one drive in a row, as tools/acevo-probe replay: frames the game had already sent are skipped
                long physics = (uint)BitConverter.ToInt32(b[0], 0);
                if (firstOfFile && lastPhysics >= 0)
                {
                    if (physics <= lastPhysics) continue;
                    offset = clock + 0.1 - time;
                }
                firstOfFile = false;
                lastPhysics = physics;
                clock = time + offset;

                var t = AcEvoSharedMemoryReader.Map(b[0][..AcEvoSharedMemoryReader.PhysicsBytes], b[1][..AcEvoSharedMemoryReader.GraphicsBytes],
                    b[2][..AcEvoSharedMemoryReader.StaticBytes], state);
                if (t == null)
                {
                    // The reader sends the last frame once more as the front end: the app closes the session
                    if (now != null) End("back to the menu");
                    now = null;
                    continue;
                }
                now = t;
                if (state.SessionIndex != session) session = state.SessionIndex;

                // ── MainWindow.OnTelemetryTick: Max before anything else
                engine.UpdateSpotter(t);

                // ── HandleSession: a replay or another car on screen is not the player's driving
                if (t.GameState is GameState.IngameReplay || t.ViewingOtherCar) { lapTracker.Hold(); continue; }

                // A new kind of session (held 1.5 s): close the recording, a new one follows, also from the menu or the pause
                int k = SessionKind(t.SessionState);
                if (active && k != 0 && k != kind && t.GameState is GameState.IngamePlaying or GameState.IngameInMenuTimeTicking or GameState.IngamePaused)
                {
                    if (double.IsNaN(kindChangeSince)) kindChangeSince = clock;
                    else if (clock - kindChangeSince >= 1.5) { End($"{SessionName(kind)} -> {t.SessionState}"); startInMenu = true; kindChangeSince = double.NaN; }
                }
                else kindChangeSince = double.NaN;

                if (!active && (t.GameState == GameState.IngamePlaying
                                || startInMenu && t.GameState is GameState.IngameInMenuTimeTicking or GameState.IngamePaused)
                    && t.TrackName.Length > 0 && t.CarName.Length > 0)
                {
                    active = true;
                    startInMenu = false;
                    kind = k;
                    sessions++;
                    maxLapDistance = 0;
                    bestLap = 0;
                    lapTracker.Reset();
                    Print("session", $"── {t.SessionState}: {t.TrackName} {t.TrackVariation}, {t.CarName}, {t.PlayerName}"
                                     + (t.LapsInEvent > 0 ? $", {t.LapsInEvent} laps" : "")
                                     + (history && weekend != null ? $"; Carlo knows {weekend.LitresPerLap:F2} l/lap, {weekend.AvgLapTime:F1} s from earlier" : ""));
                    engine.OnSessionStart(t, "Assetto Corsa EVO");
                    // CarloSessionStarted: what he measured earlier this weekend
                    if (history && weekend != null)
                        engine.SetCarloHistory(new EngineerHistory
                        {
                            LitresPerLap = weekend.LitresPerLap, FuelMultiplier = weekend.FuelMultiplier, AvgLapTime = weekend.AvgLapTime,
                            BestLapTime = weekend.BestLapTime, TyreWearPerLap = weekend.TyreWearPerLap, TyreMultiplier = weekend.TyreMultiplier,
                            Source = "earlier this weekend",
                        });
                    if (savedMap != null) engine.ApplyCornerData(savedMap, Array.Empty<PitCrewSharp.Core.Coaching.CornerRun>());
                    tracker.StartSession(t.TrackLength, t.SessionState == SessionState.Race);
                }

                if (t.LapDistance > maxLapDistance) maxLapDistance = t.LapDistance;
                if (active && t.LapsCompleted > lastLap && (lastLap > 0 || t.LapsCompleted == 1) && t.LastLapTime > 0)
                {
                    bool complete = (t.TrackLength <= 100 || maxLapDistance / t.TrackLength >= 0.9f) && t.LastLapTime >= 20f
                                    && lapTracker.NotDriven(t) == null;
                    maxLapDistance = 0;
                    if (complete)
                    {
                        bool valid = lapTracker.Valid;
                        if (valid && (bestLap <= 0 || t.LastLapTime < bestLap)) bestLap = t.LastLapTime;
                        Print("lap", $"{t.LapsCompleted}: {TimeSpan.FromSeconds(t.LastLapTime):m\\:ss\\.fff} {(valid ? "valid" : "invalid")}");
                        if (lastLap > 0) engine.OnLapCompleted(t.LastLapTime, t.BestLapTime, t.LapsCompleted, valid);
                    }
                    lapTracker.LapCompleted();
                }
                lastLap = t.LapsCompleted;
                lapTracker.Track(t, fresh: true, teleport: false, Now());

                if (active && t.Speed > 100 / 3.6f && t.PitMode == PitMode.None)
                {
                    treadFrames++;
                    for (int w = 0; w < 4; w++)
                    {
                        bool leftWheel = w is 0 or 2;
                        tread[w, 0] += leftWheel ? t.TyreTempRight[w] : t.TyreTempLeft[w];
                        tread[w, 1] += t.TyreTempCenter[w];
                        tread[w, 2] += leftWheel ? t.TyreTempLeft[w] : t.TyreTempRight[w];
                    }
                }

                tracker.Update(t);
                engine.AnalyzeTelemetry(t);

                if (t.GameState is GameState.FrontEnd or GameState.Exited) End("front end");
            }
        }
        End("end of the recording");

        Console.WriteLine();
        Console.WriteLine($"{sessions} sessions. Lines per coach: " + string.Join(", ", said.GroupBy(s => s.Persona).Select(g => $"{g.Key} {g.Count()}")));
        foreach (var g in said.GroupBy(s => s.Session))
            Console.WriteLine($"  session {g.Key}: " + string.Join(", ", g.GroupBy(s => s.Persona).Select(p => $"{p.Key} {p.Count()}")));
        Console.WriteLine("Max's calls (also the ones not spoken): " + (maxCalls.Count == 0 ? "none"
            : string.Join(", ", maxCalls.OrderByDescending(c => c.Value).Select(c => $"{c.Key} {c.Value}"))));
        var wear = said.Where(s => s.Text.Contains("wear", StringComparison.OrdinalIgnoreCase) || s.Text.Contains("worn", StringComparison.OrdinalIgnoreCase)).ToList();
        Console.WriteLine($"Lines about tyre wear: {wear.Count}" + string.Concat(wear.Select(w => $"\n  [{w.Persona}] {w.Text}")));
        if (engine.Engineer?.LatestSnapshot is { } snap)
            Console.WriteLine("Carlo's strategy at the end:\n  " + snap.Summary.Replace("\n", "\n  "));
        if (args.Contains("--carlo-log") && File.Exists(Path.Combine(logDir, "sync.log")))
        {
            Console.WriteLine("Carlo's log:");
            foreach (var line in File.ReadLines(Path.Combine(logDir, "sync.log")).Where(l => l.Contains("Carlo")))
                Console.WriteLine("  " + line);
        }
        if (args.Contains("--jack-log") && File.Exists(Path.Combine(logDir, "sync.log")))
        {
            Console.WriteLine("Jack's log:");
            foreach (var line in File.ReadLines(Path.Combine(logDir, "sync.log")).Where(l => l.Contains("Jack:")))
                Console.WriteLine("  " + line);
        }
        try { Directory.Delete(logDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return 0;
    }

    /// <summary>As MainWindow.SessionKind: practice, qualifying, race and time attack apart.</summary>
    private static int SessionKind(SessionState s) => s switch
    {
        SessionState.Practice or SessionState.Test => 1,
        SessionState.Qualify => 2,
        SessionState.Race or SessionState.FormationLap => 3,
        SessionState.TimeAttack => 4,
        _ => 0,
    };

    private static string SessionName(int kind) => kind switch { 1 => "Practice", 2 => "Qualify", 3 => "Race", 4 => "TimeAttack", _ => "-" };
}
