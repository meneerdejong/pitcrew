using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Ai;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Layer 2 of the AI coaching in the engine (Ai/CalmMoments): the lap's facts at the lap line for Jack, Carlo's numbers when
/// he made a strategy call, and every frame whether it's calm enough for one of their AI lines. Off while <see cref="Calm"/>
/// is null (the AI tab's switch). Fred and Ed's AI lines go through the commentary (RaceCommentary.AiColour).
/// </summary>
public partial class CoachingEngine
{
    /// <summary>Jack's and Carlo's AI lines in calm moments; set by the app when the driver switches them on, null when off.</summary>
    public CalmMoments? Calm { get; set; }

    /// <summary>When the car went onto the current straight (the speech clock), or null while it isn't on one.</summary>
    private DateTime? _straightSince;
    private float _calmPreviousLap;

    /// <summary>Seconds on a straight before it counts as one: not the short gap between two linked corners.</summary>
    private const double StraightSettleSeconds = 1.5;
    /// <summary>Quiet after any coach line before the AI line may come.</summary>
    private const double CalmAfterLineSeconds = 3.0;
    /// <summary>What the line must leave before the next braking zone, besides its own length.</summary>
    private const double BrakeZoneMarginSeconds = 1.5;

    /// <summary>From OnLapCompleted, after Jack's corner coach has the lap.</summary>
    private void CalmLapCompleted(float lapTime, float bestLapTime, int lapNumber, bool isValid)
    {
        float previous = _calmPreviousLap;
        _calmPreviousLap = lapTime;
        if (Calm == null || !JackEnabled || DriftMode || RallyMode || lapTime <= 0) return;
        // A lap that ends in the pit lane: the line would come in the garage, if at all (Donington 286, lap 10)
        if (_latestTelemetry?.PitMode is { } pit && pit != PitMode.None) return;
        // The best before this lap: OnLapCompleted is given the best including it
        float bestBefore = bestLapTime > 0 && lapTime <= bestLapTime + 0.0005f ? 0 : bestLapTime;
        Calm.OnLap(new CalmMoments.LapFacts(lapNumber, lapTime, isValid, bestBefore, previous,
            _offTrackLaps.Contains(lapNumber - 1), LapCornerLosses(), _cornerCoach?.FocusTurn?.Number));
    }

    /// <summary>
    /// The corners where the lap just driven lost most against the best pass, as Jack measures them: each corner's latest
    /// pass, when it belongs to the latest lap measured (the last corner of the lap may still be measuring its exit).
    /// </summary>
    private List<CalmMoments.CornerLoss> LapCornerLosses()
    {
        var losses = new List<CalmMoments.CornerLoss>();
        if (_cornerCoach?.Map is not { } map) return losses;
        var latest = map.Turns.Select(t => (Turn: t, Run: _cornerCoach.SessionRuns(t.Number).LastOrDefault())).Where(x => x.Run != null).ToList();
        if (latest.Count == 0) return losses;
        int lap = latest.Max(x => x.Run!.Lap);
        foreach (var (turn, run) in latest.Where(x => x.Run!.Lap == lap && x.Run.Valid))
        {
            if (_cornerCoach.BestRun(turn.Number) is not { } best || ReferenceEquals(best, run)) continue;
            float lost = run!.TechTime - best.TechTime;
            if (lost < 0.05f) continue;
            var differs = CornerDiagnosis.Diagnose(new[] { run }, best, turn, map)
                .Where(f => f.Score >= 1f).Take(2).Select(CalmMoments.Describe).ToList();
            losses.Add(new CalmMoments.CornerLoss(turn.Number, turn.Name, lost, differs));
        }
        return losses.OrderByDescending(l => l.LostS).Take(2).ToList();
    }

    /// <summary>
    /// From FlushCarloQueue, after Carlo said a call: a stop, fuel or the strategy (not the urgent ones: "box, box" needs no
    /// explaining, and the why would come in the pit lane). Only on track: from the garage the line would come too late.
    /// </summary>
    private void CalmStrategyCall(CoachMessage message, string said)
    {
        if (Calm == null || message.Priority >= 3 || message.Topic is not ("stop" or "fuel" or "strategy" or "raceplan")) return;
        if (_latestTelemetry is not { } t || t.PitMode != PitMode.None || t.SpeedKph < 60) return;
        if (_engineer?.LatestSnapshot is not { } s) return;
        Calm.OnStrategyCall(CalmMoments.Facts(s, t.LapsCompleted, said));
    }

    /// <summary>From AnalyzeTelemetry while racing: an AI line when one is ready and the moment is calm for it.</summary>
    private void CalmTick(TelemetryData t)
    {
        if (Calm == null) return;
        // A straight: off the brake, wheel near straight, at speed
        bool straight = t.Brake < 0.05f && Math.Abs(t.Steering) < 0.08f && t.SpeedKph > 80 && t.PitMode == PitMode.None;
        if (!straight) _straightSince = null;
        else _straightSince ??= SpeechNow;

        if (Calm.Take((coach, seconds) => CalmFor(t, coach, seconds)) is not { } line) return;
        var text = L.Agree(line.Text);
        _lastCoachMessage = SpeechNow;
        _lastInstructionAt = SpeechNow;
        OnCoachMessage?.Invoke(this, (text, line.Coach));
        // Queued behind nothing (it's calm), and dropped if something still got in front for long
        if (TtsEnabled && _ttsService.SpeechAvailable) _ttsService.SpeakQueued(text, line.Coach, maxWait: 3);
    }

    /// <summary>
    /// Nothing else needs the air for <paramref name="seconds"/>: the coaches have been quiet a moment, no countdown cue
    /// window, Max not holding the air, no car close ahead, the coach on and not asked to be quiet, and the car on a straight
    /// that lasts until the line is done (on Jack's map: the next braking zone is at least that far away at this speed).
    /// </summary>
    private bool CalmFor(TelemetryData t, string coach, double seconds)
    {
        if (!(coach == "Carlo" ? CarloEnabled : JackEnabled) || GetCurrentFrequency(coach) <= 0 || IsQuiet(coach)) return false;
        if (_straightSince is not { } since || (SpeechNow - since).TotalSeconds < StraightSettleSeconds) return false;
        if ((SpeechNow - _lastCoachMessage).TotalSeconds < CalmAfterLineSeconds) return false;
        if (_ttsService.Running && _ttsService.IsBusy) return false;
        if (_cornerCoach?.CueWindowActive == true || SpotterHolding || TrafficAhead(t)) return false;
        if (_cornerCoach?.Map is { Turns.Count: > 0 } map && t.Speed > 1f)
        {
            float toBraking = map.Turns.Min(turn => map.Forward(t.LapDistance, turn.SegmentStart));
            if (toBraking / t.Speed < seconds + BrakeZoneMarginSeconds) return false;
        }
        return true;
    }
}
