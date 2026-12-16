// The golden files of the rest of race/: the tracker on fields the commentary simulations do not have (a watched
// replay with vehicle ids, driver changes and rows that go missing; a live race with a car that disappears), the
// replay clock, review, solo commentary and coach session, the recorder with the database it writes and the reader
// that plays it back, the track geometry, the chat context, and the debug and research recordings.
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;
using PitCrewSharp.Services.Replay;
using PitCrewSharp.Services.TrackLimits;

static class RaceGen
{
    private static string H(float f) => Codec.H(f);
    private static string H(float? f) => f is float v ? Codec.H(v) : "-";
    private static string HD(double d) => Codec.HD(d);
    private static string HD(double? d) => d is double v ? Codec.HD(v) : "-";
    private static string B(bool b) => b ? "1" : "0";
    private static string B(bool? b) => b is bool v ? B(v) : "-";

    /// <summary>A large file goes in gzipped, as name.gz.</summary>
    private static void Zip(string outDir, string name, string text) => Zip(outDir, name, Encoding.UTF8.GetBytes(text));

    private static void Zip(string outDir, string name, byte[] bytes)
    {
        using var file = File.Create(Path.Combine(outDir, name + ".gz"));
        using var zip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.SmallestSize);
        zip.Write(bytes);
    }

    public static void Run(string outDir, string checkDir)
    {
        LocalizationService.Instance.SetLanguage("en");
        Rec.CheckDir = checkDir;
        Directory.CreateDirectory(checkDir);
        Field(outDir, checkDir, watched: true);
        Field(outDir, checkDir, watched: false);
        Strings(outDir);
        Replay(outDir);
        Recorder(outDir);
        Geometry(outDir);
        Recordings(outDir);
    }

    // ═══════════════════════════════════════════════════════════════
    // The tracker: a field with vehicle ids, driver changes, missing rows, a formation lap
    // ═══════════════════════════════════════════════════════════════

    private sealed class Car
    {
        public string Name = "", Vehicle = "", Class = "";
        public double Speed, Distance, LapStart;
        public int Laps;
        public float Last, Best;
        public RaceState State = RaceState.NotStarted;
        public PitMode Pit = PitMode.None;
        public bool Hidden;
        public int FinishOrder;
        public double Factor = 1;
    }

    private static void Field(string outDir, string checkDir, bool watched)
    {
        string name = watched ? "field_watched" : "field_live";
        const double dt = 0.5;
        const float length = 3000f;
        double t = 0;
        var epoch = new DateTime(2026, 11, 1, 12, 0, 0);
        var rec = new Rec(epoch, () => t) { Frames = new FrameWriter(dt, 0, 0) };
        rec.Op($"CFG\tdt={HD(dt)}\twatched={B(watched)}");
        var tracker = new ParticipantTracker { Clock = () => epoch.AddSeconds(t), InferRetirementWhenMissing = !watched };
        rec.Tracker = tracker;
        rec.Subscribe();
        rec.StartTracker(length, true);

        var rng = new Random(watched ? 21 : 22);
        var cars = new List<Car>();
        for (int i = 0; i < 9; i++)
            cars.Add(new Car
            {
                Name = i is 6 or 7 ? "Twin" : "Driver " + (char)('A' + i),
                Vehicle = watched ? "v" + i : "",
                Class = watched && i % 3 == 2 ? "GT4" : "GT3",
                Speed = 52 - i * 0.35 + rng.NextDouble() * 0.2,
                Distance = -(i * 8 + 5),
            });
        if (!watched) cars[7].Name = "Twin Two";
        int finished = 0;
        bool flag = false;

        for (int step = 0; step < 900; step++)
        {
            // the script
            foreach (var (c, i) in cars.Select((c, i) => (c, i)))
            {
                c.Factor = 1;
                if (t < 10) { c.State = RaceState.NotStarted; c.Factor = 0; }
                else if (c.State == RaceState.NotStarted) c.State = RaceState.Racing;
                if (i == 1 && t is >= 150 and < 172) c.Factor = 0.8;                 // loses a place or two
                if (i == 3) c.Pit = t is >= 100 and < 130 ? PitMode.InPit : t is >= 96 and < 100 ? PitMode.DrivingIntoPits : PitMode.None;
                if (i == 3 && c.Pit == PitMode.InPit) c.Factor = 0;
                if (i == 4 && t is >= 250 and < 256) c.Factor = 0.05;                // a sudden stop, alone
                if (i is 0 or 2 && t is >= 300 and < 304) c.Factor = 0.1;            // two cars together
                if (i == 6 && t >= 220 && c.State == RaceState.Racing) c.State = watched ? RaceState.Retired : RaceState.DNF;
                if (c.State is RaceState.Retired or RaceState.DNF) c.Factor = 0;
                if (c.State == RaceState.Finished) c.Factor = 0.5;
                c.Hidden = i == 5 && (watched ? t is >= 80 and < 120 : t >= 180)     // a missing row; live: gone for good
                           || watched && i == 8 && t is >= 330 and < 340;
                if (watched && i == 2) c.Name = t is >= 60 and < 200 ? "Relief C" : "Driver C";   // a driver change, and back
                if (watched && i == 8 && t >= 260) c.Name = "Driver A2";
            }
            foreach (var c in cars)
            {
                double before = c.Distance;
                c.Distance += c.Speed * c.Factor * dt;
                if (before < 0 && c.Distance >= 0) c.LapStart = t;
                int laps = c.Distance >= 0 ? (int)(c.Distance / length) : 0;
                if (laps > c.Laps)
                {
                    c.Laps = laps;
                    c.Last = (float)(t - c.LapStart);
                    c.LapStart = t;
                    if (c.Best <= 0 || c.Last < c.Best) c.Best = c.Last;
                    if (c.State == RaceState.Racing)
                    {
                        if (!flag && laps >= 6) flag = true;
                        if (flag) { c.State = RaceState.Finished; c.FinishOrder = ++finished; }
                    }
                }
            }
            var order = cars.Where(c => c.State is not (RaceState.Retired or RaceState.DNF))
                .OrderByDescending(c => c.State == RaceState.Finished ? c.Laps * (double)length : c.Distance).ThenBy(c => c.FinishOrder)
                .Concat(cars.Where(c => c.State is RaceState.Retired or RaceState.DNF)).ToList();
            var shown = cars.Where(c => !c.Hidden).ToList();
            var tel = new TelemetryData
            {
                GameState = watched ? GameState.IngameReplay : GameState.IngamePlaying,
                SessionState = !watched && t < 6 ? SessionState.FormationLap : SessionState.Race,
                TrackLength = step is >= 500 and < 520 && !watched ? 0 : length,
                PlayerName = watched ? "" : "Driver E",
                Position = watched ? 0 : order.IndexOf(cars[4]) + 1,
                Participants = (step == 40 && !watched ? shown.Take(1) : shown).Select(c => new ParticipantData
                {
                    IsActive = true, Name = c.Name, VehicleId = c.Vehicle, CarClass = c.Class,
                    CurrentLapDistance = (float)(((c.Distance % length) + length) % length),
                    RacePosition = order.IndexOf(c) + 1, LapsCompleted = c.Laps, Speed = (float)(c.Speed * c.Factor),
                    RaceState = c.State, PitMode = c.Pit, FastestLapTime = c.Best, LastLapTime = c.Last,
                }).ToArray(),
            };
            rec.Op("U");   // every frame leaves a line, so the tape says between which steps of the clock the update fell
            rec.TrackerUpdate(tel);
            if (step % 2 == 0) Queries(rec, tracker, order.Select(c => c.Name).ToList());
            t += dt;
            rec.Advance();
        }
        rec.Save(outDir, name);
        Zip(outDir, name + ".tape", File.ReadAllBytes(Path.Combine(checkDir, name + ".tape")));
    }

    /// <summary>What the tracker answers when asked, once a second.</summary>
    private static void Queries(Rec rec, ParticipantTracker tracker, List<string> order)
    {
        rec.Op("Q\tfield\t" + string.Join('|', tracker.Field.Select(d => $"{d.Name}:{d.Position}:{d.ClassPosition}:{B(d.IsPlayer)}")));
        var gaps = new List<string>();
        for (int i = 0; i + 1 < order.Count; i++) gaps.Add(H(tracker.GapBetween(order[i], order[i + 1])));
        rec.Op("Q\tgaps\t" + string.Join('|', order) + "\t" + string.Join(',', gaps));
        rec.Op("Q\twhy\t" + (tracker.WhyLostPlaces(order) ?? "-"));
        rec.Op($"Q\tnames\t{B(tracker.SameVehicle("Driver C", "Relief C"))}{B(tracker.SameVehicle("Driver A", "Driver A2"))}{B(tracker.SameVehicle("Driver A", "Driver B"))}"
               + $"\t{tracker.Get("Driver C")?.Name ?? "-"}\t{tracker.Get("Relief C")?.Name ?? "-"}\t{tracker.Get("Twin")?.VehicleId ?? "-"}\t{tracker.PlayerName}\t{B(tracker.IsRace)}");
    }

    // ═══════════════════════════════════════════════════════════════
    // The strings and the lines the tests need
    // ═══════════════════════════════════════════════════════════════

    private static void Strings(string outDir)
    {
        var current = (Dictionary<string, string>)typeof(LocalizationService)
            .GetField("_currentStrings", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(LocalizationService.Instance)!;
        var sb = new StringBuilder();
        foreach (var (key, value) in current.Where(p => p.Key.StartsWith("race.", StringComparison.Ordinal) || p.Key.StartsWith("ui.debug.", StringComparison.Ordinal))
                     .OrderBy(p => p.Key, StringComparer.Ordinal))
            sb.Append(key).Append('\t').Append(value.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\t", "\\t")).Append('\n');
        File.WriteAllText(Path.Combine(outDir, "strings.txt"), sb.ToString());

        var manager = new ResponseManager();
        var lines = new StringBuilder();
        foreach (string persona in new[] { "Jack", "Carlo" })
            foreach (var (trigger, variants) in manager.GetTranslatedResponsesForCoach(persona, "en").Where(p => p.Key.StartsWith("replay_", StringComparison.Ordinal))
                         .OrderBy(p => p.Key, StringComparer.Ordinal))
                lines.Append(persona).Append('\t').Append(trigger).Append('\t').Append(string.Join('\t', variants)).Append('\n');
        File.WriteAllText(Path.Combine(outDir, "coach_lines.txt"), lines.ToString());
    }

    // ═══════════════════════════════════════════════════════════════
    // Watching a replay: the clock, the review, the solo commentary, the coach session
    // ═══════════════════════════════════════════════════════════════

    private sealed class Air(StringBuilder gold, Func<double> time) : RaceCommentary.IAir
    {
        private double _last = -999;
        public bool IsClear() => time() - _last >= 6;
        public bool Say(string text, string persona, string trigger)
        {
            _last = time();
            gold.Append($"say\t{persona}\t{trigger}\t{text}\n");
            return true;
        }
    }

    private static ParticipantData[] Cars(int count, double seconds, float length, string prefix = "Car ", bool ids = false, int swapAt = -1) =>
        Enumerable.Range(0, count).Select(i =>
        {
            double speed = 48 - i * 0.6 + (swapAt >= 0 && i == 2 && seconds > swapAt ? 4 : 0);
            double distance = 400 - i * 30 + seconds * speed + (swapAt >= 0 && i == 2 && seconds > swapAt ? -(swapAt * 4) : 0);
            return new ParticipantData
            {
                IsActive = true, Name = prefix + (char)('A' + i), VehicleId = ids ? "id" + i : "", CarClass = "GT3",
                LapsCompleted = (int)(distance / length), CurrentLapDistance = (float)(distance % length), Speed = (float)speed,
                RaceState = RaceState.Racing, FastestLapTime = distance > length ? (float)(length / speed) : 0,
                LastLapTime = distance > length ? (float)(length / speed) : 0,
            };
        }).ToArray();

    private static void Rank(ParticipantData[] cars, float length)
    {
        var order = cars.OrderByDescending(p => p.LapsCompleted * (double)length + p.CurrentLapDistance).ToList();
        foreach (var p in cars) p.RacePosition = order.IndexOf(p) + 1;
    }

    private static void Replay(string outDir)
    {
        var gold = new StringBuilder();
        var epoch = new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc);

        // ── the clock ──
        void Clock(string label, IEnumerable<(double Wall, TelemetryData Frame)> frames)
        {
            gold.Append("clock\t").Append(label).Append('\n');
            var clock = new ReplayFrameClock();
            var codec = new Codec();
            foreach (var (wall, frame) in frames)
            {
                gold.Append("in\t").Append(HD(wall)).Append('\t').Append(codec.Emit(frame)).Append('\n');
                var step = clock.Read(frame, epoch.AddSeconds(wall));
                gold.Append($"step\t{step.Kind}\t{H(step.Seconds)}\t{HD(clock.ElapsedSeconds)}\n");
            }
        }

        IEnumerable<(double, TelemetryData)> FieldFrames()
        {
            double wall = 0, game = 0;
            for (int i = 0; i < 260; i++)
            {
                double rate = i < 60 ? 1 : i < 100 ? 2 : i < 130 ? 0 : i < 190 ? 4 : 1;
                if (i == 190) game -= 40;         // a scrub back
                if (i == 220) game += 300;        // a jump on
                if (i == 240) wall += 5;          // the feed gone for a while
                wall += 0.05;
                game += 0.05 * rate;
                var cars = Cars(6, game, 4000, ids: i >= 150);
                Rank(cars, 4000);
                if (i is >= 30 and < 40) cars[1].PitMode = PitMode.InPit;
                yield return (wall, new TelemetryData
                {
                    GameState = GameState.IngameReplay, SessionState = SessionState.Race, TrackName = "Imola", TrackVariation = i < 250 ? "GP" : "Short",
                    TrackLength = 4000, Participants = cars, SessionTimeRemaining = i is >= 40 and < 60 ? (float)(3600 - game) : 0,
                });
            }
        }
        Clock("field", FieldFrames());

        IEnumerable<(double, TelemetryData)> PositionFrames()
        {
            double wall = 0, position = 100;
            for (int i = 0; i < 140; i++)
            {
                float rate = i < 40 ? 1 : i < 60 ? 0 : i < 90 ? 8 : 1;
                if (i == 100) position -= 20;
                if (i == 110) position += 90;
                if (i == 125) wall += 3;
                wall += 0.05;
                position += 0.05 * rate;
                yield return (wall, new TelemetryData
                {
                    GameState = GameState.IngameReplay, SessionState = SessionState.Qualify, TrackName = "Imola", TrackLength = 4000,
                    Replay = new ReplayTelemetry
                    {
                        Active = true, PositionSeconds = i == 70 ? double.NaN : position, PlaybackSpeed = i % 7 == 3 ? null : rate,
                        TimelineId = i < 130 ? "a" : "b", FocusId = "7",
                    },
                });
            }
        }
        Clock("position", PositionFrames());

        IEnumerable<(double, TelemetryData)> MotionFrames()
        {
            double wall = 0;
            float x = 0;
            for (int i = 0; i < 160; i++)
            {
                wall += i == 120 ? 4 : 0.05;
                float moved = i is >= 40 and < 60 ? 0 : i == 90 ? 900 : 2.5f;
                x += moved;
                bool focus = i < 100;
                yield return (wall, new TelemetryData
                {
                    GameState = GameState.IngameReplay, SessionState = SessionState.Race, TrackName = "Stage", TrackLength = i < 150 ? 0 : 50,
                    Speed = 50,
                    Replay = i >= 140 ? null : new ReplayTelemetry
                    {
                        Active = true, FocusId = "car", FocusWorldPosition = focus ? new[] { x, 1f, -x * 0.5f } : null,
                        VehicleTelemetryAvailable = i % 3 != 0, PlaybackSpeed = i is >= 70 and < 80 ? 2f : i is >= 80 and < 85 ? 0f : null,
                    },
                    OtherCars = focus ? Array.Empty<CarPosition>() : new[]
                    {
                        new CarPosition { Id = "a", X = x, Y = 0, Z = 3 }, new CarPosition { Id = "b", X = x * 0.9f, Y = 0, Z = -3 },
                        new CarPosition { Id = "c", X = i % 2 == 0 ? float.NaN : 5, Y = 0, Z = 0 },
                    },
                });
            }
        }
        Clock("motion", MotionFrames());

        // ── the review ──
        gold.Append("review\n");
        {
            var review = new ReplayDrivingReview();
            var codec = new Codec();
            var rng = new Random(31);
            for (int i = 0; i < 2400; i++)
            {
                double time = i * 0.05;
                int phase = (int)(time / 6) % 4;            // roll, brake with the fronts locked, roll, brake with the rears locked
                bool braking = phase is 1 or 3 && time % 6 < 1.4;
                float speed = 55 - (braking ? (float)(time % 6) * 8 : 0);
                float roll = speed / 0.33f;
                var t = new TelemetryData
                {
                    GameState = GameState.IngameReplay, Speed = speed, Throttle = braking ? 0 : 0.5f, Brake = braking ? 0.8f : 0,
                    Steering = i % 400 == 399 ? 0.2f : 0.01f, BrakeBias = i < 1200 ? 0.56f : 56f,
                    TyreRPS = braking
                        ? phase == 1 ? new[] { roll * 0.3f, roll * 0.3f, roll, roll } : new[] { roll, roll, roll * 0.3f, roll * 0.3f }
                        : new[] { roll, roll, roll, roll },
                    ABSActive = i is >= 1500 and < 1560,
                    PitMode = i is >= 1700 and < 1720 ? PitMode.DrivingIntoPits : PitMode.None,
                    ViewingOtherCar = i is >= 2000 and < 2050,
                    Replay = i < 800 ? null : new ReplayTelemetry
                    {
                        Active = true, FocusId = i < 1900 ? "me" : "other", VehicleTelemetryAvailable = true, InputsAvailable = i != 1000,
                        WheelTelemetryAvailable = true,
                    },
                };
                float seconds = i % 97 == 96 ? 0.5f : 0.05f;
                gold.Append("in\t").Append(H(seconds)).Append('\t').Append(codec.Emit(t)).Append('\n');
                review.Observe(t, seconds);
                if (i % 4 == 0 && review.Take() is { } line) gold.Append($"line\t{line.Persona}\t{line.Trigger}\n");
                if (i == 1300) { review.ClearPending(); gold.Append("clear\n"); }
            }
        }

        // ── the solo commentary ──
        gold.Append("solo\n");
        {
            double now = 0;
            var lines = Rec.Lines(41);
            var solo = new ReplaySoloCommentary(lines, new Air(gold, () => now));
            var codec = new Codec();
            for (int i = 0; i < 1500; i++)
            {
                now = i * 0.5;
                bool braking = i % 90 is >= 80 and < 84;
                var t = new TelemetryData
                {
                    TrackName = i < 1200 ? "Spa-Francorchamps" : "Monza", TrackVariation = "",
                    Speed = braking ? 30 : 60 + (i % 200) * 0.1f, Brake = braking ? 0.9f : 0,
                    Replay = i is >= 500 and < 520 ? null : new ReplayTelemetry
                    {
                        FocusId = i < 700 ? "a" : "b", VehicleTelemetryAvailable = i is < 300 or >= 400, InputsAvailable = i % 150 != 149,
                    },
                };
                if (i == 600) { solo.Suspend(now); gold.Append("suspend\n"); }
                if (i == 900) { solo.Reset(); gold.Append("reset\n"); }
                if (i == 1000) { solo.CircuitHistoryAvailable = false; gold.Append("nohistory\n"); }
                gold.Append("in\t").Append(HD(now)).Append('\t').Append(codec.Emit(t)).Append('\n');
                solo.Observe(t, now);
            }
        }

        // ── the coach session ──
        gold.Append("session\n");
        {
            ReplayMode.Start(1);
            double wall = 0;
            int stops = 0;
            var session = new ReplayCoachSession(Rec.Lines(51), new Air(gold, () => wall), () => stops++)
            {
                WallClock = () => epoch.AddSeconds(wall),
                CornerName = d => d is > 1000 and < 1200 ? "Turn 3" : "",
            };
            var codec = new Codec();
            double game = 0;
            for (int i = 0; i < 1800; i++)
            {
                wall += 0.2;
                bool paused = i is >= 400 and < 415;
                if (!paused) game += 0.2;
                if (i == 750) game += 200;                           // a scrub
                var cars = Cars(7, game, 4200, ids: true, swapAt: 60);
                Rank(cars, 4200);
                if (i is >= 1000 and < 1150) cars[4].PitMode = PitMode.InPit;
                bool live = i >= 1500;                                // then: driving again
                var t = new TelemetryData
                {
                    GameState = live ? GameState.IngamePlaying : paused ? GameState.IngamePaused : GameState.IngameReplay,
                    SessionState = SessionState.Race, RaceState = RaceState.Racing, TrackName = "Imola", TrackVariation = "GP", TrackLength = 4200,
                    NumParticipants = cars.Length, Participants = cars, LapsInEvent = 20, AmbientTemp = 22, TrackTemp = 31,
                    Speed = 50, Throttle = 0.5f, TyreRPS = new[] { 150f, 150f, 150f, 150f },
                    Replay = live ? null : new ReplayTelemetry
                    {
                        Active = true, FocusId = i < 1250 ? "id0" : "id3", TimelineId = "race", FieldAvailable = i is < 1350 or >= 1400,
                        WeatherAvailable = i % 2 == 0, VehicleTelemetryAvailable = true, InputsAvailable = true, WheelTelemetryAvailable = true,
                    },
                };
                string game_name = i < 1650 ? "Le Mans Ultimate" : i < 1700 ? "Unknown Game" : "lmu";
                if (i == 1725) session.ManualViewing = true;
                if (i == 1600) { session.CheckFeed(); gold.Append("checkfeed\n"); }
                gold.Append("in\t").Append(HD(wall)).Append('\t').Append(game_name).Append('\t').Append(codec.Emit(t)).Append('\n');
                bool mine = session.Process(t, game_name);
                gold.Append($"out\t{B(mine)}{B(session.Watching)}{B(session.Playing)}\t{session.Session}\t{stops}\t{session.Tracker.Field.Count}\t{B(session.Commentary != null)}\n");
            }
            session.Stop();
            gold.Append($"stopped\t{stops}\n");
        }
        Zip(outDir, "replay.golden", gold.ToString());
        Console.WriteLine($"replay.golden: {gold.Length / 1024} KB");
    }

    // ═══════════════════════════════════════════════════════════════
    // The recorder, the database it writes, the reader that plays it back, the chat context
    // ═══════════════════════════════════════════════════════════════

    private sealed class Hooks(StringBuilder gold) : SessionRecorder.IHooks
    {
        private void Line(string text) => gold.Append("hook\t").Append(text).Append('\n');
        public void Log(string action, string detail) => Line($"log\t{action}\t{detail}");
        public void SessionStarting(TelemetryData t) => Line("starting");
        public void SessionStarted(TelemetryData t, int sessionId) => Line($"started\t{sessionId}");
        public void LapSaved(TelemetryData t, int storedLap, bool valid, bool first) => Line($"lap\t{storedLap}\t{B(valid)}\t{B(first)}");
        public void LapCountChangedUnsaved(TelemetryData t) => Line($"lapcount\t{t.LapsCompleted}");
        public void SessionClosing() => Line("closing");
        public void SessionEnding(int sessionId) => Line($"ending\t{sessionId}");
        public void SessionEnded(int sessionId, int records) => Line($"ended\t{sessionId}\t{records}");
        public void SessionCleared() => Line("cleared");
        public void TelemetrySaved(int records) { if (records % 50 == 1) Line($"saved\t{records}"); }
        public void SetupSaved(TelemetryData t) => Line("setup");
    }

    private static readonly HashSet<string> Volatile = new(StringComparer.OrdinalIgnoreCase)
    {
        "started_at", "ended_at", "timestamp", "client_session_id", "created_at", "updated_at",
    };

    /// <summary>The rows of a table without the columns that hold the time of the run, each as its changes against the row before.</summary>
    private static void Dump(System.Data.Common.DbConnection conn, string table, StringBuilder gold)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT * FROM {table} ORDER BY id";
        using var row = cmd.ExecuteReader();
        var last = new string[row.FieldCount];
        while (row.Read())
        {
            var parts = new List<string>();
            for (int i = 0; i < row.FieldCount; i++)
            {
                string name = row.GetName(i);
                if (Volatile.Contains(name)) continue;
                object v = row.GetValue(i);
                string text = v switch
                {
                    DBNull => "~",
                    long n => n.ToString(CultureInfo.InvariantCulture),
                    double d => "r" + HD(d),
                    string s => "'" + s,
                    _ => "?" + v.GetType().Name,
                };
                if (text == last[i]) continue;
                last[i] = text;
                parts.Add(name + "=" + text);
            }
            gold.Append("db\t").Append(table).Append('\t').Append(string.Join('\t', parts)).Append('\n');
        }
    }

    private static void Recorder(string outDir)
    {
        string dir = Path.Combine(Path.GetTempPath(), "pitcrew-racegen-db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var gold = new StringBuilder();
        var store = new LocalTelemetryStore();
        if (!store.Initialize(dir)) throw new InvalidOperationException("the store did not start");
        string db = Directory.GetFiles(dir, "*.db").Single();

        double clock = 1_800_000_000;   // seconds since the Unix epoch
        DateTime Utc() => DateTime.UnixEpoch.AddSeconds(clock);
        var recorder = new SessionRecorder(store, () => "Automobilista 2", new Hooks(gold)) { UtcNow = Utc, Now = Utc };
        var codec = new Codec();
        const float length = 2000f;
        const double dt = 0.4;
        uint sequence = 0;
        double distance = 0, lapStart = 0;
        int laps = 0;
        float last = 0, best = 0;
        bool invalid = false;
        var rng = new Random(61);

        void Tick(TelemetryData t, bool watching = false)
        {
            gold.Append("in\t").Append(HD(clock)).Append('\t').Append(B(watching)).Append('\t').Append(codec.Emit(t)).Append('\n');
            recorder.Classify(t, watching);
            if (recorder.Frame(t)) recorder.EndIfInMenu(t);
            recorder.CaptureSetupIfDue(t);
            recorder.SaveTelemetryIfLive(t);
            clock += dt;
        }

        TelemetryData Frame(SessionState session, GameState state = GameState.IngamePlaying, double speed = 62, bool advance = true)
        {
            if (advance)
            {
                distance += speed * dt;
                if ((int)(distance / length) > laps)
                {
                    laps = (int)(distance / length);
                    last = (float)(clock - lapStart);
                    lapStart = clock;
                    if (!invalid && (best <= 0 || last < best)) best = last;
                    invalid = false;
                }
            }
            float lap = (float)(distance % length);
            return new TelemetryData
            {
                SequenceNumber = advance ? ++sequence : sequence, Version = 14,
                GameState = state, SessionState = session, RaceState = RaceState.Racing,
                TrackName = "Brands Hatch", TrackVariation = "Indy", CarName = "Ginetta G55", CarClass = "GT4", TrackLength = length,
                Position = 3, NumParticipants = 12, CurrentLap = laps + 1, LapsCompleted = laps, LapDistance = lap,
                CurrentSector = (int)(lap / (length / 3)), LapInvalidated = invalid,
                CurrentLapTime = (float)(clock - lapStart), LastLapTime = last, BestLapTime = best,
                Sector1Time = lap > length / 3 ? 10.7f : 0, Sector2Time = lap > 2 * length / 3 ? 10.8f : 0, Sector3Time = 0,
                SplitTimeAhead = 1.25f, SplitTimeBehind = -0.75f,
                Throttle = (float)rng.NextDouble(), Brake = (float)(rng.NextDouble() * 0.2), Steering = (float)(rng.NextDouble() - 0.5), Clutch = 0, Handbrake = 0,
                Speed = (float)speed, RPM = 6000 + lap, MaxRPM = 8200, Gear = 4, NumGears = 6, BoostAmount = 0.1f, EngineTorque = 310.5f,
                TurboBoostPressure = 1.1f, BrakeBias = 0.58f, AntiLockSetting = 3, TractionControlSetting = 2,
                FuelLevel = (float)(0.8 - distance * 0.00001), FuelCapacity = 90,
                LocalAcceleration = new[] { 1.5f, -0.2f, 3.25f }, Orientation = new[] { 0.01f, lap * 0.001f, 0.02f },
                WorldPosition = new[] { lap, 12.5f, -lap * 0.5f }, AngularVelocity = new[] { 0.1f, 0.2f, 0.3f }, LocalVelocity = new[] { 0.4f, 0.5f, (float)-speed },
                TyreTemp = new[] { 81f, 82f, 83f, 84f }, TyreTempLeft = new[] { 80f, 81f, 82f, 83f }, TyreTempCenter = new[] { 85f, 86f, 87f, 88f },
                TyreTempRight = new[] { 90f, 91f, 92f, 93f }, TyreWear = new[] { 0.01f, 0.02f, 0.03f, 0.04f }, TyrePressure = new[] { 180f, 181f, 175f, 176f },
                BrakeTemp = new[] { 400f, 410f, 300f, 310f }, BrakeDamage = new[] { 0f, 0.1f, 0f, 0f }, SuspensionDamage = new[] { 0f, 0f, 0.2f, 0f },
                SuspensionTravel = new[] { 0.05f, 0.06f, 0.07f, 0.08f }, RideHeight = new[] { 0.05f, 0.051f, 0.07f, 0.071f },
                TyreRPS = new[] { 190f, 191f, 192f, 193f }, Terrain = new uint[] { 0, 1, 2, 3 },
                TyreTreadTemp = new[] { 350f, 351f, 352f, 353f }, TyreLayerTemp = new[] { 340f, 341f, 342f, 343f },
                TyreCarcassTemp = new[] { 330f, 331f, 332f, 333f }, TyreRimTemp = new[] { 320f, 321f, 322f, 323f },
                TyreInternalAirTemp = new[] { 310f, 311f, 312f, 313f }, TyreHeightAboveGround = new[] { 0f, 0f, 0.01f, 0f },
                WheelLocalPositionY = new[] { 0.3f, 0.31f, 0.32f, 0.33f }, TyreCompound = new[] { "Soft", "Soft", "Medium", "Medium" },
                TyreSlipAngle = laps % 2 == 0 ? new[] { 1f, 2f, 3f, 4f } : null, TyreLoad = new[] { 3000f, 3100f, 3200f, 3300f },
                SteeringShaftTorque = laps == 1 ? 4.5f : float.NaN,
                SteeringForceRaw = laps == 1 ? -1.25f : float.NaN,
                OilTemp = 105, WaterTemp = 88, AmbientTemp = 21.5f, TrackTemp = 30.25f, AeroDamage = 0.05f, EngineDamage = 0, CrashState = 0,
                ClutchTemp = 420, ClutchWear = 0.01f, PitMode = PitMode.None, PitSchedule = PitSchedule.None, HighestFlag = FlagColour.Green,
                FlagReason = FlagReason.None, YellowFlagState = YellowFlagState.NoFlag, DrsState = 0,
                ErsDeploymentMode = ErsDeploymentMode.Balanced, BatteryCharge = laps > 1 ? 0.6f : -1, ElectricMotorState = 2, BrakeMigration = -1, MotorMap = laps > 2 ? 4 : -1,
                RainDensity = 0.1f, SnowDensity = 0, WindSpeed = 3.5f, Wings = new[] { 4f, 9f },
                WorldFastestSector1 = 10.1f, WorldFastestSector2 = 10.2f, WorldFastestSector3 = 10.3f, NumSectors = 3,
                TyresOut = laps == 2 ? 1 : -1,
                TrackLimits = laps >= 3 ? new TrackLimitTelemetry { Source = "test", WheelsOutside = 1, LapValid = !invalid, JoinedLapValidityKnown = true, JoinedPreviousLapValid = laps % 2 == 0 } : null,
            };
        }

        // the menu, then practice: the start mid-lap, laps, one made invalid, a replay watched, a pause
        for (int i = 0; i < 5; i++) Tick(new TelemetryData { GameState = GameState.FrontEnd });
        for (int i = 0; i < 350; i++)
        {
            if (i == 115) invalid = true;
            if (i is >= 150 and < 165) { Tick(Frame(SessionState.Practice, GameState.IngameReplay, advance: false), watching: i < 158); continue; }
            if (i is >= 200 and < 205) { Tick(Frame(SessionState.Practice, GameState.IngamePaused, advance: false)); continue; }
            if (i is >= 250 and < 253) { Tick(Frame(SessionState.Practice, advance: false)); continue; }   // repeated frames
            Tick(Frame(SessionState.Practice));
        }
        // on to the race of the same event: its menu, the formation lap, laps, a restart, a lap with a jump to the pits
        for (int i = 0; i < 6; i++) Tick(Frame(SessionState.Race, GameState.IngameInMenuTimeTicking, advance: false));
        distance = 0; laps = 0; last = 0; best = 0; lapStart = clock;
        for (int i = 0; i < 310; i++)
        {
            if (i == 165) { distance = 0; laps = 0; lapStart = clock; }                 // the race restarted
            if (i == 250) distance += 900;                                             // a jump
            Tick(Frame(i < 10 ? SessionState.FormationLap : SessionState.Race));
        }
        for (int i = 0; i < 4; i++) Tick(new TelemetryData { GameState = GameState.FrontEnd, TrackName = "Brands Hatch", CarName = "Ginetta G55" });
        // a time attack that another game cuts off
        distance = 0; laps = 0; last = 0; best = 0; lapStart = clock;
        for (int i = 0; i < 20; i++) Tick(Frame(SessionState.TimeAttack));
        recorder.ForgetSessionForNewGame();
        gold.Append($"state\t{recorder.SessionId}\t{recorder.LastLap}\t{recorder.RecordCount}\t{recorder.TrackName}|{recorder.SessionType}\n");

        store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        string recorded = Path.Combine(dir, "recorded.db");
        using (var conn = LocalTelemetryDatabase.CreateConnection(db, readOnly: false, pooling: false))
        {
            conn.Open();
            foreach (string table in new[] { "sessions", "lap_times", "telemetry" }) Dump(conn, table, gold);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "VACUUM INTO '" + recorded.Replace("'", "''") + "'";
            cmd.ExecuteNonQuery();
        }
        Zip(outDir, "recorder.golden", gold.ToString());
        Zip(outDir, "recorded.db", File.ReadAllBytes(recorded));
        Console.WriteLine($"recorder.golden: {gold.Length / 1024} KB, recorded.db: {new FileInfo(recorded).Length / 1024} KB");

        // ── the reader on that database ──
        var read = new StringBuilder();
        using (var reader = new RecordedSessionReader(recorded, new[] { 1, 2, 99, 3 }))
        {
            read.Append($"sessions\t{string.Join(',', reader.SessionIds)}\t{reader.TotalFrames}\t{reader.GameName}\n");
            var frames = new Codec();
            for (int i = 0; i < 6000 && !reader.Finished; i++)
            {
                var t = reader.ReadTelemetry();
                if (t == null) { read.Append("none\n"); continue; }
                read.Append($"f\t{reader.RecordedAt.Ticks}\t{reader.GameName}\t{frames.Emit(t)}\n");
            }
            read.Append($"end\t{B(reader.Finished)}\t{reader.FramesRead}\t{B(reader.IsConnected)}\n");
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Zip(outDir, "reader.golden", read.ToString());
        Console.WriteLine($"reader.golden: {read.Length / 1024} KB");

        // ── the chat context from that database ──
        string copy = Path.Combine(Path.GetTempPath(), "pitcrew-racegen-sum-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(copy);
        File.Copy(recorded, Path.Combine(copy, Path.GetFileName(db)));
        var summaryStore = new LocalTelemetryStore();
        if (!summaryStore.Initialize(copy)) throw new InvalidOperationException("the store did not start");
        var summarizer = new RaceDataSummarizer(summaryStore);
        var text = new StringBuilder();
        void Section(string name, string body)
        {
            foreach (var s in summaryStore.GetAllSessions()) body = body.Replace($"{s.StartedAt:g}", "<date>");
            text.Append("== ").Append(name).Append('\n').Append(body.Replace("\r\n", "\n")).Append("\n==\n");
        }
        Section("summary", summarizer.GetDriverSummary());
        Section("track", summarizer.GetDriverSummaryForTrack("Brands Hatch"));
        Section("no track", summarizer.GetDriverSummaryForTrack("Nowhere"));
        foreach (string persona in new[] { "Jack", "Carlo", "Fred", "Someone" }) Section("before " + persona, summarizer.GetPersonaContext(persona));
        var live = Frame(SessionState.Race);
        live.LapsInEvent = 25; live.SessionTimeRemaining = 754; live.Position = 4; live.NumParticipants = 3;
        live.TyreTemp = new[] { 65f, 79f, 108f, 130f }; live.TyreWear = new[] { 0.9f, 0.7f, 0.5f, 0.1f };
        live.BrakeTemp = new[] { 150f, 480f, 650f, 850f }; live.RainDensity = 0.45f; live.WindSpeed = 7;
        live.Participants = new[]
        {
            new ParticipantData { IsActive = true, Name = "Second", RacePosition = 2 }, new ParticipantData { IsActive = true, Name = "First", RacePosition = 1 },
            new ParticipantData { IsActive = false, Name = "Gone", RacePosition = 3 }, new ParticipantData { IsActive = true, Name = "Third", RacePosition = 3 },
        };
        text.Append("live\t").Append(new Codec().Emit(live)).Append('\n');
        summarizer.SetLiveSession(live, null, null, null);
        foreach (string persona in new[] { "Jack", "Carlo", "Fred" }) Section("live " + persona, summarizer.GetPersonaContext(persona));
        summaryStore.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.WriteAllText(Path.Combine(outDir, "summarizer.golden"), text.ToString());
        try { Directory.Delete(dir, true); Directory.Delete(copy, true); } catch (IOException) { }
    }

    // ═══════════════════════════════════════════════════════════════
    // The track geometry
    // ═══════════════════════════════════════════════════════════════

    private static byte[] Aiw(int points, int declared, double width = 4, string extra = "")
    {
        var sb = new StringBuilder();
        sb.Append("\uFEFF// a made-up track\r\nnumber_waypoints = ").Append(declared).Append("\r\n[Main]\r\nfoo=(1,2)\r\n[Waypoint]\ntimes=(1,2)\r");
        for (int i = 0; i < points; i++)
        {
            double a = i * 2 * Math.PI / points;
            string F(double v) => v.ToString("R", CultureInfo.InvariantCulture);
            sb.Append($"wp_pos=({F(Math.Round(Math.Cos(a) * 200, 3))}, {F(Math.Round(Math.Sin(a * 2) * 6, 3))}, {F(Math.Round(Math.Sin(a) * 120, 3))}) // p{i}\n");
            sb.Append($"wp_perp=({F(Math.Round(Math.Cos(a), 4))},0,{F(Math.Round(Math.Sin(a), 4))})\n");
            sb.Append($"wp_width=({F(width + i % 3)},{F(5.5 + i % 2)})\nwp_dwidth=(8,8)\nwp_score=(0,{i * 10})\nwp_branchID=(0)\n");
            sb.Append($"WP_PTRS=({(i + points - 1) % points},{(i + 1) % points},-1,0)\n");
        }
        sb.Append(extra);
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static byte[] Gcl(bool subdivided, int flawed = 0)
    {
        using var memory = new MemoryStream();
        using var w = new BinaryWriter(memory);
        var triangles = new List<(float[] V, uint Flag)>();
        for (int i = 0; i < 24; i++)
        {
            float x = -200 + i * 17, z = -100 + (i % 5) * 40, y = i % 4;
            triangles.Add((new[] { x, y, z, x + 60, y + 1, z + 5, x + 10, y, z + 70 }, (uint)(1 + i % 3)));
        }
        triangles.Add((new[] { 0f, 0f, 0f, 0f, 10f, 0f, 0f, 0f, 10f }, 9u));                    // vertical: no XZ area
        triangles.Add((new[] { -5000f, 0f, -5000f, 5000f, 0f, -5000f, 0f, 2f, 5000f }, 7u));     // too large for the bins
        w.Write(0x10000001u); w.Write((uint)triangles.Count); w.Write(flawed == 1 ? 50f : 100f); w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1u); w.Write(1u);
        foreach (var (v, flag) in triangles) { foreach (float x in v) w.Write(x); w.Write(flag); }
        void Cell(uint refs, uint marker, float scale, IEnumerable<uint> ids)
        {
            w.Write(refs); w.Write(marker); w.Write(marker); w.Write(0f); w.Write(0f); w.Write(0f); w.Write(scale);
            foreach (uint id in ids) w.Write(id);
        }
        var all = Enumerable.Range(0, triangles.Count).Select(i => (uint)i).ToList();
        if (flawed == 2) all[3] = (uint)triangles.Count;
        if (flawed == 3) all.RemoveAt(5);
        if (!subdivided) Cell((uint)all.Count, 0, flawed == 4 ? 1f : 10f, all);
        else
        {
            Cell(0, 10, 10f, Array.Empty<uint>());
            for (int i = 0; i < 100; i++)
            {
                if (i == 7)
                {
                    Cell(0, 10, 1f, Array.Empty<uint>());
                    for (int k = 0; k < 100; k++) Cell(k == 0 ? (uint)all.Count : 0, 0, 0.1f, k == 0 ? all : Enumerable.Empty<uint>());
                }
                else Cell(0, 0, 1f, Array.Empty<uint>());
            }
        }
        if (flawed == 5) w.Write(0u);
        return memory.ToArray();
    }

    private static void Geometry(string outDir)
    {
        var gold = new StringBuilder();
        var rng = new Random(71);
        var points = new List<Vector3> { Vector3.Zero, new(200, 0, 0), new(-10, 3, 4), new(1e6f, 0, 1e6f), new(float.NaN, 0, 0), new(0, float.PositiveInfinity, 0) };
        for (int i = 0; i < 150; i++) points.Add(new((float)(rng.NextDouble() * 500 - 250), (float)(rng.NextDouble() * 12 - 4), (float)(rng.NextDouble() * 300 - 150)));

        void Case(string label, byte[] aiw, byte[] gcl, bool queries)
        {
            gold.Append($"case\t{label}\t{Convert.ToBase64String(aiw)}\t{Convert.ToBase64String(gcl)}\n");
            Ams2TrackGeometry g;
            try { g = Ams2TrackGeometry.Parse(aiw, gcl, "made-up:" + label); }
            catch (InvalidDataException e) { gold.Append("error\t").Append(e.Message).Append('\n'); return; }
            gold.Append($"parsed\t{B(g.HasAiCorridor)}{B(g.HasCutMesh)}\t{g.Source}\t{string.Join(" | ", g.Anomalies)}\n");
            if (!queries) return;
            foreach (var p in points)
            {
                Ams2TrackGeometry.Observation o;
                try { o = g.Query(p); }
                catch (ArgumentOutOfRangeException) { gold.Append($"q\t{H(p.X)},{H(p.Y)},{H(p.Z)}\tnone\n"); continue; }
                gold.Append($"q\t{H(p.X)},{H(p.Y)},{H(p.Z)}\t{HD(o.AiLeftM)}\t{HD(o.AiRightM)}\t{HD(o.LateralM)}\t{HD(o.AiDistanceM)}\t"
                            + $"{(o.Flags == null ? "-" : string.Join(',', o.Flags))}\t{o.TriangleMatches?.ToString() ?? "-"}\t{HD(o.MinimumHeightDeltaM)}\t{HD(o.MaximumHeightDeltaM)}\t"
                            + $"{HD(o.Ai3dDistanceM)}\t{HD(o.AiXzOnlyDistanceM)}\t{HD(o.AiHeightDeltaM)}\t{HD(o.AiXzOnlyHeightDeltaM)}\t{HD(o.AiSecond3dDistanceM)}\t{B(o.AiProjectionSegmentDiffers)}\n");
            }
        }

        var aiw = Aiw(36, 36);
        Case("whole", aiw, Gcl(false), true);
        Case("subdivided", aiw, Gcl(true), true);
        Case("corridor only", aiw, Gcl(false, 2), true);
        Case("mesh only", Aiw(36, 35), Gcl(false), true);
        Case("wrong size", aiw, Gcl(false, 1), false);
        Case("omitted reference", aiw, Gcl(false, 3), false);
        Case("wrong scale", aiw, Gcl(false, 4), false);
        Case("data left", aiw, Gcl(false, 5), false);
        Case("truncated", aiw, Gcl(false)[..100], false);
        Case("short", aiw, new byte[10], false);
        Case("negative width", Aiw(12, 12, -1), Gcl(false), false);
        Case("duplicate field", Aiw(12, 12, 4, "wp_pos=(1,2,3)\nwp_pos2=(1)\nwp_perp=(0,0,1)\nwp_perp=(0,0,1)\n"), Gcl(false), false);
        Case("bad number", Aiw(12, 12, 4, "wp_pos=(1,x,3)\n"), Gcl(false), false);
        Case("no end", Aiw(12, 12, 4, "wp_pos=(1,2,3\n"), Gcl(false), false);
        Case("bad count", Encoding.UTF8.GetBytes("number_waypoints=many\n"), Gcl(false), false);
        Case("not text", new byte[] { 0x6e, 0xff, 0xfe, 0x41 }, Gcl(false), false);
        Case("nothing", Array.Empty<byte>(), Array.Empty<byte>(), false);
        Case("both bad", Aiw(12, 11), Gcl(false, 2), false);
        Case("open chain", Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Aiw(6, 6)).Replace("WP_PTRS=(4,0,-1,0)", "WP_PTRS=(4,3,-1,0)")), Gcl(false), false);

        var names = new[] { "Spa-Francorchamps_2022_Physics.bff", "Spa-Francorchamps_2022_RX_Physics.bff", "a-b_Physics.bff", "a_b_Physics.bff", "x-y_physics.BFF", "x_y_Physics.bff" };
        foreach (string candidate in new[] { "Spa_Francorchamps_2022", "Spa_Francorchamps_2021", "a_b", "a-b", "x_y", "X-Y", "none" })
            gold.Append($"match\t{string.Join('|', names)}\t{candidate}\t{string.Join('|', Ams2TrackGeometryService.MatchArchiveNames(names, candidate))}\n");
        Zip(outDir, "geometry.golden", gold.ToString());
        Console.WriteLine($"geometry.golden: {gold.Length / 1024} KB");
    }

    // ═══════════════════════════════════════════════════════════════
    // The debug recording and the research recording (the times of the run taken out)
    // ═══════════════════════════════════════════════════════════════

    private static void Recordings(string outDir)
    {
        string dir = Path.Combine(Path.GetTempPath(), "pitcrew-racegen-rec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var frames = new List<TelemetryData?>
        {
            null,
            new()
            {
                GameState = GameState.IngamePlaying, SessionState = SessionState.Race, RaceState = RaceState.Racing, TrackName = "N\u00fcrburgring <GP>", CarName = "Car \"A\" + B",
                TrackVariation = "GP", Speed = 51.3f, RPM = 7123.5f, MaxRPM = 8000, Gear = 4, Throttle = 0.123456789f, Brake = 1e-5f, Steering = -0.5f,
                LapsCompleted = 3, CurrentLap = 4, LapDistance = 1234.5f, CurrentLapTime = 42.125f, LastLapTime = 91.3f, BestLapTime = 90.05f, Position = 2, NumParticipants = 20,
                FuelLevel = 0.5f, FuelCapacity = 100, TyreTemp = new[] { 80f, 81.5f, 79.25f, 1.5e8f }, TyreWear = new[] { 0f, 0.1f, 0.25f, 1f }, Version = 14,
                LapInvalidated = true, LapValidityKnown = true, TyresOut = 2, SequenceNumber = 77, TrackLength = 5148, WorldPosition = new[] { 1.5f, float.NaN, -3f },
                Orientation = new[] { 0.1f, 0.2f, 0.3f }, PreviousLapValid = false, TrackLimitWarnings = 2, PenaltyReason = 5,
                TrackLimits = new TrackLimitTelemetry { Source = "test", WheelsOutside = 2, LapValid = false, PathLateralM = 1.25 },
            },
            new() { GameState = GameState.IngamePaused, SessionState = SessionState.Practice, TrackName = "A", CarName = "B", TyresOut = -1 },
        };

        var statuses = new List<string>();
        var debug = new DebugRecorder { FallbackDirectory = Path.Combine(dir, "fallback") };
        debug.OnStatusMessage += (_, m) => statuses.Add(m);
        debug.RecordEvent("early", "not recording yet");
        debug.StartRecording(Path.Combine(dir, "debug"));
        foreach (var t in frames)
        {
            debug.RecordFrame(t, new AppDiagnostics { CurrentSessionId = 5, LocalRecordCount = 100, SharedMemoryConnected = true, DbInitialized = true, DbPath = "C:\\data\\telemetry.db", DbSizeBytes = 123456789012, DbTotalRecords = 7, LastCoachMessage = t == null ? null : "Box, box" });
            debug.RecordFrame(t, new AppDiagnostics());     // too soon: left out
            debug.RecordEvent("tts", "a line \u2014 with a dash");
            Thread.Sleep(520);
        }
        string? path = debug.StopRecording();
        string json = File.ReadAllText(path!);
        json = System.Text.RegularExpressions.Regex.Replace(json, "\"WallClock\": \"[^\"]*\"", "\"WallClock\": \"<t>\"");
        json = System.Text.RegularExpressions.Regex.Replace(json, "\"ElapsedSeconds\": [-0-9.Ee+]+", "\"ElapsedSeconds\": 0");
        json = System.Text.RegularExpressions.Regex.Replace(json, "\"DiagMessage\": \"PitCrew Debug Recording started[^\"]*\"", "\"DiagMessage\": \"<header>\"");
        File.WriteAllText(Path.Combine(outDir, "debug.golden.json"), json.Replace("\r\n", "\n"));
        File.WriteAllText(Path.Combine(outDir, "debug.status.txt"), string.Join('\n', statuses.Select(s => s.Replace(Path.GetFileName(path!), "<file>"))) + "\n");

        string research;
        using (var recorder = new TrackResearchRecorder(Path.Combine(dir, "research")))
        {
            research = recorder.Path;
            foreach (var t in frames)
            {
                recorder.Record("Automobilista 2", t, t == null ? null : "Ready", replay: t == null);
                recorder.Record("Assetto <Corsa>", t, null, replay: false);
            }
        }
        string rows = File.ReadAllText(research);
        rows = System.Text.RegularExpressions.Regex.Replace(rows, "\"(utc|source_time)\":\"[^\"]*\"", "\"$1\":\"<t>\"");
        rows = System.Text.RegularExpressions.Regex.Replace(rows, "\"elapsed_seconds\":[-0-9.Ee+]+", "\"elapsed_seconds\":0");
        File.WriteAllText(Path.Combine(outDir, "research.golden.jsonl"), rows.Replace("\r\n", "\n"));
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }
}
