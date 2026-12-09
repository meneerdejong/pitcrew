using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>One driver in one custom AI file of the game folder, with the skills AMS2 reads for him (by XML name).</summary>
    public sealed record AiFileEntry(string File, DateTime WrittenUtc, string Name, string LiveryName,
        IReadOnlyDictionary<string, float> Skills);

    /// <summary>One lap of one car, as <see cref="AiLapLog"/> saw it end. Skills are null for the player and for a car whose
    /// name is in no custom AI file of its class.</summary>
    public sealed record AiLapRecord
    {
        public int SessionId { get; init; }
        public DateTime AtUtc { get; init; }
        public string SessionType { get; init; } = "";
        public string Track { get; init; } = "";
        public string TrackVariation { get; init; } = "";
        public string DriverName { get; init; } = "";
        public bool IsPlayer { get; init; }
        public string CarClass { get; init; } = "";
        public string CarName { get; init; } = "";
        /// <summary>The lap just completed: 1 is the first (from the grid in a race).</summary>
        public int Lap { get; init; }
        public float LapTime { get; init; }
        /// <summary>The game marked the lap invalid at some point during it (a cut, a lap with a reset).</summary>
        public bool Invalid { get; init; }
        /// <summary>In the pit lane or garage at some point of the lap: an in- or out-lap.</summary>
        public bool PitLap { get; init; }
        /// <summary>The whole lap was watched (not joined halfway, no laps skipped): <see cref="Traffic"/> covers all of it.</summary>
        public bool SeenWhole { get; init; }
        /// <summary>Share of the lap with another car less than <see cref="AiLapLog.TrafficSeconds"/> ahead on the track.</summary>
        public float Traffic { get; init; }
        public int Position { get; init; }
        public float RainDensity { get; init; }
        public float AmbientTemp { get; init; }
        public float TrackTemp { get; init; }
        /// <summary>The custom AI file (class file name) the skills come from, and when it was written.</summary>
        public string? AiFile { get; init; }
        public DateTime? AiFileWrittenUtc { get; init; }
        /// <summary>The name is in more than one file that fits the class: the newest was taken.</summary>
        public bool AiAmbiguous { get; init; }
        public IReadOnlyDictionary<string, float>? Skills { get; init; }
    }

    /// <summary>
    /// One duel lap of a race: a lap the attacker started within <see cref="PassCalibration.DuelGap"/> behind the defender,
    /// both of a class and on the same lap, and how it ended at the line (GapAfter below zero: he got by). The lap times are
    /// from the line crossings; Pit and Invalid say either car was in the pit lane or had the lap marked. The skills are the
    /// AI files' (aggression, defending, race skill ...), null for the player. What AMS2 does with aggression and defending
    /// is learnt from these (PassCalibration, tools/champ-sim --ai-laps).
    /// </summary>
    public sealed record AiDuelRecord
    {
        public int SessionId { get; init; }
        public DateTime AtUtc { get; init; }
        public string Track { get; init; } = "";
        public string TrackVariation { get; init; } = "";
        public string CarClass { get; init; } = "";
        /// <summary>The lap the duel was on (2 is the first possible: the start is no duel).</summary>
        public int Lap { get; init; }
        public string Attacker { get; init; } = "";
        public string Defender { get; init; } = "";
        public bool AttackerIsPlayer { get; init; }
        public bool DefenderIsPlayer { get; init; }
        public double GapBefore { get; init; }
        public double GapAfter { get; init; }
        public bool Passed => GapAfter < 0;
        public double AttackerLapTime { get; init; }
        public double DefenderLapTime { get; init; }
        public bool Pit { get; init; }
        public bool Invalid { get; init; }
        public string? AttackerFile { get; init; }
        public string? DefenderFile { get; init; }
        public IReadOnlyDictionary<string, float>? AttackerSkills { get; init; }
        public IReadOnlyDictionary<string, float>? DefenderSkills { get; init; }
    }

    /// <summary>
    /// The laps of the AI cars next to the skills AMS2 gave them (22 October 2026, the first step towards an offline
    /// championship where every player races the others as AI). What lap time a race_skill of 0.62 gives is not known: it
    /// differs per class and track, and AMS2's own opponent slider, which shared memory does not show, moves it too. Every
    /// AMS2 race already holds the answer: the custom AI file says what each AI was given, and the participant list says what
    /// lap time came of it. Compared within one session, the slider, the track, the car and the weather are the same for all.
    ///
    /// The skills are read from the files in the game folder when the session starts, not from the championship in memory:
    /// that is what AMS2 loaded, whoever wrote it (a championship, the PitCrew server's list, the player's own file). The
    /// player's own laps go along without skills, for comparing a human with the AI in the same race later.
    /// </summary>
    public sealed class AiLapLog
    {
        /// <summary>A car less than this far ahead (in seconds at the follower's speed) makes the lap one in traffic.</summary>
        public const float TrafficSeconds = 1.0f;

        /// <summary>How long a completed lap may wait for the game to show its time (the counter can move first).</summary>
        public const double LapTimeWait = 2.0;

        private sealed class Car
        {
            public int Laps;
            public float LastLapTime;
            public bool SeenWhole;
            public bool Invalid, Pit;
            public int Frames, TrafficFrames;
            // A lap that ended while the game still showed the previous lap time
            public int PendingLap;
            public DateTime PendingSince;
            public bool PendingInvalid, PendingPit, PendingSeenWhole;
            public float PendingTraffic;
            public int PendingPosition;
        }

        private readonly Dictionary<string, Car> _cars = new();
        private Dictionary<string, List<AiFileEntry>> _byName = new();
        private int _sessionId;

        /// <summary>Duels: who crossed the line when, per lap completed; the duel laps under way; the ones that ended.</summary>
        private readonly Dictionary<int, List<(string Name, string Class, DateTime At, int Position)>> _line = new();
        private readonly List<OpenDuel> _open = new();
        private readonly List<AiDuelRecord> _duels = new();

        private sealed class OpenDuel
        {
            public string Attacker = "", Defender = "", Class = "";
            public int Lap;
            public double GapBefore;
            public DateTime AttackerStart, DefenderStart, Deadline;
            public DateTime? AttackerEnd, DefenderEnd;
            public int AttackerEndPosition, DefenderEndPosition;
            public bool Pit, Invalid;
        }

        /// <summary>The duel laps that ended since the last call (races only).</summary>
        public List<AiDuelRecord> TakeDuels()
        {
            var done = _duels.ToList();
            _duels.Clear();
            return done;
        }

        /// <summary>How many names of the AI files the session knows (for the log).</summary>
        public int KnownDrivers => _byName.Count;

        public static string NameKey(string? name) =>
            new string((name ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

        /// <summary>Every driver of every custom AI file in <paramref name="dir"/>. A file that does not read is skipped.</summary>
        public static List<AiFileEntry> ReadFiles(string? dir)
        {
            var entries = new List<AiFileEntry>();
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return entries;
            foreach (var path in Directory.GetFiles(dir, "*.xml"))
            {
                List<Driver> drivers;
                try { drivers = XmlImporter.Import(path); }
                catch (Exception) { continue; }
                var file = Path.GetFileNameWithoutExtension(path);
                var written = File.GetLastWriteTimeUtc(path);
                foreach (var d in drivers)
                {
                    var skills = DriverFields.GameXml
                        .Where(f => f.Kind == FieldKind.Decimal)
                        .ToDictionary(f => f.Xml!, f => f.GetFloat(d));
                    entries.Add(new AiFileEntry(file, written, d.Name, d.LiveryName, skills));
                }
            }
            return entries;
        }

        /// <summary>A new session: forget the cars, and take the AI files as they are now.</summary>
        public void StartSession(int sessionId, IEnumerable<AiFileEntry> files)
        {
            _sessionId = sessionId;
            _cars.Clear();
            ClearDuels();
            _byName = files.GroupBy(e => NameKey(e.Name)).Where(g => g.Key.Length > 0)
                .ToDictionary(g => g.Key, g => g.ToList());
        }

        /// <summary>
        /// A frame of the game. Returns the laps that ended (usually none). Only frames of a running session: no replays, no
        /// frozen frames (the caller checks).
        /// </summary>
        public List<AiLapRecord> Frame(TelemetryData t, DateTime nowUtc)
        {
            var done = new List<AiLapRecord>();
            var cars = t.Participants?.Where(p => p.IsActive && !string.IsNullOrWhiteSpace(p.Name)).ToList();
            if (cars == null || cars.Count == 0) return done;

            var inTraffic = InTraffic(cars, t.TrackLength);
            for (int i = 0; i < cars.Count; i++)
            {
                var p = cars[i];
                bool pit = p.PitMode != PitMode.None;
                if (!_cars.TryGetValue(p.Name, out var c) || p.LapsCompleted < c.Laps)
                {
                    // A restart: the line of the race before means nothing now
                    if (c != null) ClearDuels();
                    // First seen, or a restart (the counter went back). Seen from the grid the first lap is watched whole; joined
                    // halfway through a lap its time is still the game's, but what happened in it was not seen.
                    _cars[p.Name] = new Car
                    {
                        Laps = p.LapsCompleted, LastLapTime = p.LastLapTime, Pit = pit,
                        SeenWhole = p.LapsCompleted == 0 && p.RaceState == RaceState.NotStarted,
                    };
                    continue;
                }

                if (c.PendingLap > 0)
                {
                    // The time of the lap shows up as a change of the last lap time. Still the old one after two seconds: no
                    // time for this lap (AMS2 shows none for some laps), and the old one is not this lap's.
                    if (p.LastLapTime > 0 && Math.Abs(p.LastLapTime - c.LastLapTime) > 0.0005f)
                    {
                        done.Add(Record(t, p, c, nowUtc));
                        c.PendingLap = 0;
                    }
                    else if ((nowUtc - c.PendingSince).TotalSeconds >= LapTimeWait)
                        c.PendingLap = 0;
                }

                if (p.LapsCompleted > c.Laps)
                {
                    bool continuous = p.LapsCompleted == c.Laps + 1;
                    Crossed(t, p, continuous, pitLap: c.Pit, invalidLap: c.Invalid, nowUtc);
                    // A lap still waiting for its time when the next one ends is dropped: which time is whose is not sure
                    c.PendingLap = p.LapsCompleted;
                    c.PendingSince = nowUtc;
                    c.PendingInvalid = c.Invalid;
                    c.PendingPit = c.Pit;
                    c.PendingSeenWhole = c.SeenWhole && p.LapsCompleted == c.Laps + 1;
                    c.PendingTraffic = c.Frames > 0 ? c.TrafficFrames / (float)c.Frames : 0f;
                    c.PendingPosition = p.RacePosition;
                    c.Laps = p.LapsCompleted;
                    c.Invalid = false;
                    c.Pit = pit;   // leaving the pits starts an out-lap
                    c.Frames = c.TrafficFrames = 0;
                    c.SeenWhole = true;

                    bool shownAlready = p.LastLapTime > 0 && Math.Abs(p.LastLapTime - c.LastLapTime) > 0.0005f;
                    if (shownAlready)
                    {
                        done.Add(Record(t, p, c, nowUtc));
                        c.PendingLap = 0;
                    }
                }

                c.LastLapTime = p.LastLapTime;
                c.Invalid |= p.LapInvalidated;
                c.Pit |= pit;
                c.Frames++;
                if (inTraffic[i]) c.TrafficFrames++;
            }
            return done;
        }

        private AiLapRecord Record(TelemetryData t, ParticipantData p, Car c, DateTime nowUtc)
        {
            bool isPlayer = !string.IsNullOrEmpty(t.PlayerName) ? p.Name == t.PlayerName : p.RacePosition == t.Position;
            bool ambiguous = false;
            var entry = isPlayer ? null : Lookup(p.Name, p.CarClass, out ambiguous);
            return new AiLapRecord
            {
                SessionId = _sessionId,
                AtUtc = nowUtc,
                SessionType = t.SessionState.ToString(),
                Track = t.TrackName ?? "",
                TrackVariation = t.TrackVariation ?? "",
                DriverName = p.Name,
                IsPlayer = isPlayer,
                CarClass = p.CarClass ?? "",
                CarName = p.CarName ?? "",
                Lap = c.PendingLap,
                LapTime = p.LastLapTime,
                Invalid = c.PendingInvalid,
                PitLap = c.PendingPit,
                SeenWhole = c.PendingSeenWhole,
                Traffic = c.PendingTraffic,
                Position = c.PendingPosition,
                RainDensity = t.RainDensity,
                AmbientTemp = t.AmbientTemp,
                TrackTemp = t.TrackTemp,
                AiFile = entry?.File,
                AiFileWrittenUtc = entry?.WrittenUtc,
                AiAmbiguous = entry != null && ambiguous,
                Skills = entry?.Skills,
            };
        }

        private void ClearDuels()
        {
            _line.Clear();
            _open.Clear();
        }

        /// <summary>
        /// A car crossed the line (in a race). It ends the duel laps it was in; and a car of its class that crossed for this
        /// lap within <see cref="PassCalibration.DuelGap"/> before it makes the next lap a duel. Only a car that crossed every
        /// line counts as the one ahead: the list holds only crossings seen as they happened.
        /// </summary>
        private void Crossed(TelemetryData t, ParticipantData p, bool continuous, bool pitLap, bool invalidLap, DateTime at)
        {
            if (t.SessionState != SessionState.Race) return;
            string cls = p.CarClass ?? "";
            int lap = p.LapsCompleted;

            foreach (var d in _open.Where(d => d.Lap == lap && (d.Attacker == p.Name || d.Defender == p.Name)).ToList())
            {
                if (d.Attacker == p.Name) (d.AttackerEnd, d.AttackerEndPosition) = (at, p.RacePosition);
                else (d.DefenderEnd, d.DefenderEndPosition) = (at, p.RacePosition);
                d.Pit |= pitLap;
                d.Invalid |= invalidLap;
                if (d.AttackerEnd is { } attackerEnd && d.DefenderEnd is { } defenderEnd)
                {
                    _open.Remove(d);
                    _duels.Add(Finish(t, d, attackerEnd, defenderEnd));
                }
            }
            // One of them pitted for long, retired or left the list: no outcome
            _open.RemoveAll(d => at > d.Deadline);

            if (!_line.TryGetValue(lap, out var crossed)) _line[lap] = crossed = new();
            if (continuous)
            {
                // Crossed in the same frame: the game's order says who was ahead
                var ahead = crossed.Where(x => x.Class == cls && x.Name != p.Name && (x.At < at || x.Position < p.RacePosition))
                    .OrderByDescending(x => x.At).ThenByDescending(x => x.Position).FirstOrDefault();
                if (ahead.Name != null && (at - ahead.At).TotalSeconds <= PassCalibration.DuelGap)
                {
                    double lastLap = _cars.TryGetValue(p.Name, out var c) && c.LastLapTime > 0 ? c.LastLapTime : 300;
                    _open.Add(new OpenDuel
                    {
                        Attacker = p.Name, Defender = ahead.Name, Class = cls, Lap = lap + 1,
                        GapBefore = (at - ahead.At).TotalSeconds, AttackerStart = at, DefenderStart = ahead.At,
                        Deadline = at.AddSeconds(Math.Max(120, 2 * lastLap)),
                    });
                }
            }
            crossed.Add((p.Name, cls, at, p.RacePosition));
        }

        private AiDuelRecord Finish(TelemetryData t, OpenDuel d, DateTime attackerEnd, DateTime defenderEnd)
        {
            bool IsPlayer(string name) => !string.IsNullOrEmpty(t.PlayerName)
                ? name == t.PlayerName
                : t.Participants?.Any(q => q.Name == name && q.RacePosition == t.Position) == true;
            bool attackerIsPlayer = IsPlayer(d.Attacker), defenderIsPlayer = IsPlayer(d.Defender);
            var attacker = attackerIsPlayer ? null : Lookup(d.Attacker, d.Class, out _);
            var defender = defenderIsPlayer ? null : Lookup(d.Defender, d.Class, out _);
            return new AiDuelRecord
            {
                SessionId = _sessionId,
                AtUtc = attackerEnd > defenderEnd ? attackerEnd : defenderEnd,
                Track = t.TrackName ?? "",
                TrackVariation = t.TrackVariation ?? "",
                CarClass = d.Class,
                Lap = d.Lap,
                Attacker = d.Attacker,
                Defender = d.Defender,
                AttackerIsPlayer = attackerIsPlayer,
                DefenderIsPlayer = defenderIsPlayer,
                GapBefore = d.GapBefore,
                GapAfter = attackerEnd != defenderEnd
                    ? (attackerEnd - defenderEnd).TotalSeconds
                    : d.AttackerEndPosition < d.DefenderEndPosition ? -0.001 : 0.001,   // the same frame: by the game's order
                AttackerLapTime = (attackerEnd - d.AttackerStart).TotalSeconds,
                DefenderLapTime = (defenderEnd - d.DefenderStart).TotalSeconds,
                Pit = d.Pit,
                Invalid = d.Invalid,
                AttackerFile = attacker?.File,
                DefenderFile = defender?.File,
                AttackerSkills = attacker?.Skills,
                DefenderSkills = defender?.Skills,
            };
        }

        /// <summary>
        /// The file entry for this name in this class. AMS2 reads the file of the class being raced, so a name that is only in
        /// another class's file has no skills here. Without a class name from the game, a single entry is taken.
        /// </summary>
        public AiFileEntry? Lookup(string name, string? carClass, out bool ambiguous)
        {
            ambiguous = false;
            if (!_byName.TryGetValue(NameKey(name), out var entries) || entries.Count == 0) return null;
            if (string.IsNullOrWhiteSpace(carClass))
            {
                ambiguous = entries.Count > 1;
                return entries.OrderByDescending(e => e.WrittenUtc).First();
            }
            var fitting = entries.Where(e => Ams2Verification.MatchClass(e.File, carClass) == PlanMatch.Match).ToList();
            if (fitting.Count == 0) return null;
            ambiguous = fitting.Count > 1;
            return fitting.OrderByDescending(e => e.WrittenUtc).First();
        }

        /// <summary>For every car: is another car less than <see cref="TrafficSeconds"/> ahead of it on the track?</summary>
        private static bool[] InTraffic(List<ParticipantData> cars, float trackLength)
        {
            var result = new bool[cars.Count];
            if (trackLength < 100) return result;
            for (int i = 0; i < cars.Count; i++)
            {
                var a = cars[i];
                if (a.PitMode != PitMode.None || a.CurrentLapDistance < 0) continue;
                float reach = Math.Max(a.Speed, 10f) * TrafficSeconds;
                for (int j = 0; j < cars.Count && !result[i]; j++)
                {
                    if (i == j) continue;
                    var b = cars[j];
                    if (b.PitMode != PitMode.None || b.CurrentLapDistance < 0) continue;
                    float ahead = (b.CurrentLapDistance - a.CurrentLapDistance) % trackLength;
                    if (ahead < 0) ahead += trackLength;
                    if (ahead > 0.5f && ahead < reach) result[i] = true;
                }
            }
            return result;
        }
    }
}
