// One session through the real C# coaching engine (its clock replaced, see VirtualClock.cs), written down twice:
//  - the tape (<name>.tape.gz): the time, every frame (Codec) and every call into the engine, in order;
//  - the transcript (<name>.golden): per call, everything the engine raised (its events in order, then its sync.log lines).
// engine/replay_tests.rs plays the tape through the Rust engine and holds it to the transcript line for line.
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.Strategy;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;
using PitCrewSharp.Services.Replay;

sealed class Run
{
    /// <summary>Every session starts at the same virtual moment; the tape's times count from it, in ticks.</summary>
    public static readonly long Epoch = new DateTime(2026, 11, 20, 10, 0, 0).Ticks;
    /// <summary>A frame every sixteenth of a second: exact in ticks, in seconds as a double and in milliseconds * 10.</summary>
    public const long FrameTicks = TimeSpan.TicksPerSecond / 16;
    public const double Dt = 1.0 / 16;

    public readonly CoachingEngine Engine;
    public readonly ParticipantTracker Tracker;
    public readonly ResponseManager Responses;
    public readonly string Game;
    public readonly string Name;
    private readonly string _outDir;
    private readonly StringBuilder _tape = new();
    private readonly List<string> _transcript = new();
    private readonly List<string> _pending = new();
    private readonly Codec _codec = new();
    private readonly Decoder _decoder = new();
    private readonly string _syncLog;
    private long _syncOffset;
    private int _call;
    public TelemetryData Frame = new();
    public int Lines => _transcript.Count;

    public static string Fmt(float f) => Codec.H(f);
    private static string B(bool b) => b ? "true" : "false";

    public Run(string name, string lang, string game, string outDir)
    {
        Name = name;
        Game = game;
        _outDir = outDir;
        VirtualClock.Clear();
        VirtualClock.Faults.Clear();
        VirtualClock.Ticks = Epoch;
        ReplayMode.Start(1);
        LocalizationService.Instance.SetLanguage(lang);
        Responses = new ResponseManager();
        Responses.SetLanguage(lang);
        Engine = new CoachingEngine(Responses, new TtsService()) { ForceFeedbackWheel = false };
        Engine.InitCornerCoach(new CornerCoachPhrases(Responses), new CuePlayer());
        Tracker = new ParticipantTracker { Clock = () => VirtualClock.Now };
        Engine.SetParticipantTracker(Tracker);

        Engine.OnCoachMessage += (_, e) => _pending.Add($"say {e.Persona}: {e.Message}");
        Engine.OnAwareness += line => _pending.Add("aware " + line);
        Engine.OnSpotter += line => _pending.Add("spot " + line);
        Engine.OnPitSetupAdvice += (_, list) =>
        {
            _pending.Add($"pitadvice {list.Count}");
            foreach (var (trigger, message) in list) _pending.Add($"  {trigger}: {message}");
        };
        Engine.OnCarloSetupAdvice += (_, a) => _pending.AddRange(SetupAdviceLines(a));
        Engine.OnCarloStrategy += (_, s) => _pending.Add(
            $"strategy {Fmt(s.LitresPerLap)} {Fmt(s.TotalLaps)} {s.NowLap} {s.FuelSourceKind} | {s.SummaryEnglish.Replace("\r", "").Replace("\n", " / ")}");
        Engine.OnCarloMeasurement += (_, h) => _pending.Add(
            $"measure {Fmt(h.LitresPerLap)} {Fmt(h.FuelMultiplier)} {Fmt(h.AvgLapTime)} {Fmt(h.BestLapTime)} {Fmt(h.TyreWearPerLap)} {Fmt(h.TyreMultiplier)} {h.Source}");
        Engine.OnCornerMapReady += (_, map) =>
        {
            _pending.Add($"map {map.Turns.Count} provisional={B(map.Provisional)} {Fmt(map.TrackLength)}");
            foreach (var turn in map.Turns)
                _pending.Add($"  turn {turn.Number} {Fmt(turn.Start)} {Fmt(turn.Apex)} {Fmt(turn.End)} {B(turn.Left)} {turn.Kind} {turn.Name ?? "~"}");
        };
        Engine.OnCoachFocus += (turn, kind, rung) => _pending.Add($"focus {turn} {kind} {rung}");
        Engine.OnExperimentEvent += (_, e) => _pending.Add($"experiment {e.Kind}");
        Engine.OnExperimentDone += (_, o) => _pending.Add("experiment done");

        _syncLog = Path.Combine(AppLog.Folder, "sync.log");
        _syncOffset = File.Exists(_syncLog) ? new FileInfo(_syncLog).Length : 0;
        _tape.Append($"session {name}\nlang {lang}\ngame {game}\n");
    }

    public static IEnumerable<string> SetupAdviceLines(SetupAdvice a)
    {
        yield return $"setupadvice laps={a.Laps} enough={B(a.Enough)} wet={B(a.Wet)} car={a.CarDescription} changes={a.Changes.Count} checks={a.Checks.Count} notadjustable={a.NotAdjustable.Count}";
        foreach (var c in a.Changes)
            yield return $"  change {c.Param} {c.Axle} {c.Direction} {c.Why} {Fmt(c.Evidence)} {c.Severity} {c.Current ?? "~"} {B(c.Verified)} [{string.Join(",", c.Spots.Select(Fmt))}]";
        foreach (var c in a.Checks)
            yield return $"  check {c.Area} {Fmt(c.A)} {Fmt(c.B)} {Fmt(c.C)}";
        foreach (var s in a.NotAdjustable)
            yield return $"  notadjustable {s}";
    }

    // ── The tape ──

    /// <summary>Moves the clock on by <paramref name="ticks"/> (a multiple of a sixteenth of a second).</summary>
    public void Advance(long ticks)
    {
        if (ticks <= 0 || ticks % FrameTicks != 0) throw new InvalidOperationException("time moves in sixteenths of a second");
        VirtualClock.Ticks += ticks;
        _tape.Append($"T {VirtualClock.Ticks - Epoch}\n");
    }

    public double Seconds => (VirtualClock.Ticks - Epoch) / (double)TimeSpan.TicksPerSecond;

    /// <summary>The frame the generator built, written out and read back: the engine gets the read-back one.</summary>
    public TelemetryData Push(TelemetryData built)
    {
        string line = _codec.Emit(built);
        _tape.Append("F ").Append(line).Append('\n');
        Frame = _decoder.Apply(line);
        return Frame;
    }

    /// <summary>The HUD modes the host sets on the engine before the session work (SessionHost): not a call.</summary>
    public void Modes(bool drift, bool destruction, bool rally)
    {
        if (Engine.DriftMode == drift && Engine.DestructionMode == destruction && Engine.RallyMode == rally) return;
        Engine.DriftMode = drift;
        Engine.DestructionMode = destruction;
        Engine.RallyMode = rally;
        _tape.Append($"M {(drift ? 1 : 0)} {(destruction ? 1 : 0)} {(rally ? 1 : 0)}\n");
    }

    /// <summary>A call into the engine: the timers that are due first (as the Rust engine's pump), then the call.</summary>
    private void Call(string line, Action action, bool pumpAfter = false)
    {
        _call++;
        _tape.Append("C ").Append(line).Append('\n');
        VirtualClock.Pump();
        action();
        if (pumpAfter) VirtualClock.Pump();
        Flush(line);
    }

    private void Flush(string line)
    {
        var logs = ReadSyncLog();
        if (_pending.Count == 0 && logs.Count == 0 && VirtualClock.Faults.Count == 0) return;
        _transcript.Add($"@{_call} {Seconds.ToString("F4", CultureInfo.InvariantCulture)} {line}");
        _transcript.AddRange(_pending);
        foreach (var log in logs) _transcript.Add("log " + log);
        foreach (var fault in VirtualClock.Faults) _transcript.Add("fault " + fault);
        _pending.Clear();
        VirtualClock.Faults.Clear();
    }

    private static readonly Regex Stamp = new(@"^\[\d\d:\d\d:\d\d\.\d\d\d\] ");

    private List<string> ReadSyncLog()
    {
        var lines = new List<string>();
        if (!File.Exists(_syncLog)) return lines;
        long length = new FileInfo(_syncLog).Length;
        if (length < _syncOffset) _syncOffset = 0;   // rotated
        if (length == _syncOffset) return lines;
        using var stream = new FileStream(_syncLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(_syncOffset, SeekOrigin.Begin);
        var bytes = new byte[length - _syncOffset];
        stream.ReadExactly(bytes);
        _syncOffset = length;
        foreach (var raw in Encoding.UTF8.GetString(bytes).Split(Environment.NewLine))
        {
            if (raw.Length == 0) continue;
            lines.Add(Stamp.Replace(raw, ""));
        }
        return lines;
    }

    // ── The calls the tape knows ──

    public bool View() { bool w = false; Call("view", () => w = Engine.UpdateReplayViewing(Frame, Game)); return w; }
    public void Spot() => Call("spot", () => Engine.UpdateSpotter(Frame));
    public void Start() => Call("start", () => Engine.OnSessionStart(Frame, Game));
    public void FieldStart() => Call("fieldstart", () => Tracker.StartSession(Frame.TrackLength, Frame.SessionState == SessionState.Race));
    public void Field() => Call("field", () => Tracker.Update(Frame));
    public void Analyze() => Call("analyze", () => Engine.AnalyzeTelemetry(Frame), pumpAfter: true);
    public void Pump() => Call("pump", () => { });

    public void Lap(float time, float best, int number, bool valid) =>
        Call($"lap {Fmt(time)} {Fmt(best)} {number} {(valid ? 1 : 0)}", () => Engine.OnLapCompleted(time, best, number, valid), pumpAfter: true);

    public void Setup(float bias, float[] pressures, float wingFront, float wingRear, int abs, int tc) =>
        Call($"setup {Fmt(bias)} {string.Join(",", pressures.Select(Fmt))} {Fmt(wingFront)} {Fmt(wingRear)} {abs} {tc}",
            () => Engine.OnSetupReceived(bias, pressures, wingFront, wingRear, abs, tc));

    // The modes (DesktopModeController): the scorer and the stage tracker read the frame, and their events go to the
    // engine once the update is done (the Rust host cannot call the engine from inside the update; the C# app does, with
    // the tracker halfway through its update: here both engines get the tracker as it is after it).
    public readonly DriftScorer DriftScorer = new();
    public readonly RallyStageTracker RallyTracker = new();
    private readonly List<DriftEvent> _driftEvents = new();
    private readonly List<RallyEvent> _rallyEvents = new();
    private bool _modesHooked;

    private void HookModes()
    {
        if (_modesHooked) return;
        _modesHooked = true;
        DriftScorer.Event += (_, e) => _driftEvents.Add(e);
        RallyTracker.Event += (_, e) => _rallyEvents.Add(e);
    }

    public void DriftUpdate(float dt)
    {
        HookModes();
        Call($"drift {Fmt(dt)}", () =>
        {
            DriftScorer.Update(Frame, dt);
            var events = _driftEvents.ToList();
            _driftEvents.Clear();
            foreach (var e in events) Engine.OnDriftEvent(e, DriftScorer.Stats.ChainsBanked);
        });
    }

    public void RallyUpdate(float dt)
    {
        HookModes();
        Call($"rally {Fmt(dt)}", () =>
        {
            var t = Frame;
            var (condition, area) = RallyStageTracker.ConditionOf(t, null);
            RallyTracker.Update(new RallyFrame(dt, t.SpeedKph, t.CurrentLapTime, t.LapDistance,
                t.TrackLength > 0 ? t.TrackLength : float.NaN, t.LapsCompleted >= 1,
                t.LastLapTime > 0 ? t.LastLapTime : float.NaN, t.LastCollisionMagnitude, condition, area, 0));
            var events = _rallyEvents.ToList();
            _rallyEvents.Clear();
            foreach (var e in events)
            {
                _pending.Add($"rallyevent {e.Kind}");
                Engine.OnRallyEvent(e, RallyTracker, "");
            }
        });
    }

    public void Frequency(string coach, string session, int value) =>
        Call($"frequency {coach} {session} {value}", () => Engine.SetSessionFrequency(coach, session, value));

    /// <summary>What the driver said on the talk button, routed as the app routes it (TalkRoute).</summary>
    public void Ask(string heard)
    {
        Call("ask " + heard, () =>
        {
            var lang = Responses.CurrentLanguage;
            var r = TalkBack.Understand(heard, lang);
            if (r == null) { _pending.Add("heard nothing to answer"); return; }
            _pending.Add($"heard {r.Ask} coach={(r.Coach.Length == 0 ? "~" : r.Coach)} everyone={B(r.Everyone)}");
            string answer = TalkRoute.Answer(Engine, r);
            _pending.Add("answer " + (answer.Length == 0 ? "~" : answer));
        });
    }

    // ── The end ──

    /// <summary>The transcript as name.golden, the tape as tape.tape.gz (null: no tape, another session wrote the same one).</summary>
    public void Save(string? tape)
    {
        Directory.CreateDirectory(_outDir);
        File.WriteAllText(Path.Combine(_outDir, Name + ".golden"), string.Join("\n", _transcript) + "\n", new UTF8Encoding(false));
        Console.WriteLine($"  {Name}: {_call} calls, {_transcript.Count} lines, tape {_tape.Length / 1024} KB before gzip");
        if (tape == null) return;
        using (var file = File.Create(Path.Combine(_outDir, tape + ".tape.gz")))
        using (var zip = new GZipStream(file, CompressionLevel.SmallestSize))
        {
            var bytes = Encoding.UTF8.GetBytes(_tape.ToString());
            zip.Write(bytes, 0, bytes.Length);
        }
    }
}

/// <summary>
/// Where a question goes (the app's talk-back routing, kept small): Carlo's questions to Carlo, a quiet lap to the coaches
/// named, Jack's questions and corner requests to Jack, Fred's to Fred, a reaction to the coach named or Jack. The Rust test
/// has the same table (replay_tests.rs, route).
/// </summary>
static class TalkRoute
{
    public static string Answer(CoachingEngine engine, TalkBackRequest r)
    {
        string[] coaches = r.Everyone || r.Coach.Length == 0 ? new[] { "Jack", "Carlo", "Fred" } : new[] { r.Coach };
        if (r.ForCarlo) return engine.AnswerQuestion(r.Ask);
        switch (r.Ask)
        {
            case TalkBackAsk.Quiet: return engine.SetQuiet(coaches, true);
            case TalkBackAsk.TalkAgain: return engine.SetQuiet(coaches, false);
            case TalkBackAsk.Corner:
            case TalkBackAsk.Traffic:
            case TalkBackAsk.NoTraffic:
                return engine.TellJack(r);
            case TalkBackAsk.HowAmIDoing:
            case TalkBackAsk.WhereLosing:
            case TalkBackAsk.BrakePoint:
            case TalkBackAsk.HowWasLap:
            case TalkBackAsk.WhatToWorkOn:
            case TalkBackAsk.TrackLimits:
            case TalkBackAsk.Gear:
                return engine.AskJack(r);
            case TalkBackAsk.RaceStatus:
            case TalkBackAsk.Leader:
            case TalkBackAsk.FastestLap:
                return engine.AskFred(r);
            case TalkBackAsk.MuteThat:
                return engine.MuteLast(r.Coach);
            case TalkBackAsk.Thanks:
            case TalkBackAsk.RadioCheck:
            case TalkBackAsk.Frustrated:
            case TalkBackAsk.Tired:
            case TalkBackAsk.Happy:
            case TalkBackAsk.Sorry:
                return engine.React(r, "Jack");
            default:
                return "";
        }
    }
}
