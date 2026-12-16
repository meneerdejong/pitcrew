namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// Jack on the brake trainer's zones (13 December 2026). The owner, after his first drives with the beeps: Jack's count-down
/// was in the way of them, "I rather have Jack comment on what the driver did", and "he should not forget to compliment
/// drivers when they do well". So while Jack does not count down (the beeps do it, or the player switched his count-down off)
/// and the brake trainer is on, he says after a braking zone how it went: the one thing that stood out
/// (<see cref="BrakeZoneResult.Verdict"/>), or praise for a zone mostly in the green.
///
/// Not after every corner: one line at most every <see cref="BrakeTalkGap"/> seconds (praise after <see cref="BrakePraiseGap"/>), the newest zone replacing a line still
/// waiting (it is about a corner further back), a line that has not found a straight in <see cref="BrakeTalkLife"/> seconds
/// is dropped, and the same thing about the same corner not again within <see cref="BrakeTalkRepeatLaps"/> laps. Praise
/// comes the first time a corner goes well, when it goes well after a miss ("that's better"), and again after a few laps of
/// it going well. The corner Jack is working on gets his own feedback on it instead (FocusFeedback).
/// </summary>
public sealed partial class CornerCoach
{
    public const string BrakeTalkTopic = "tech-brake";
    /// <summary>Seconds between two lines about the brake trainer's zones; praise, short and the thing not to forget, sooner.</summary>
    public const float BrakeTalkGap = 15f, BrakePraiseGap = 8f;
    /// <summary>How long such a line may wait for a straight (s): later it is about a corner long gone.</summary>
    public const float BrakeTalkLife = 15f;
    /// <summary>Laps before the same word about the same corner comes again.</summary>
    public const int BrakeTalkRepeatLaps = 3;

    private readonly Dictionary<int, (BrakeZoneVerdict Verdict, int Lap)> _brakeSaid = new();
    private readonly Dictionary<int, BrakeZoneVerdict> _brakeLast = new();
    private float _brakeTalkAt = float.NegativeInfinity;

    private void ResetBrakeTalk()
    {
        _brakeSaid.Clear();
        _brakeLast.Clear();
        _brakeTalkAt = float.NegativeInfinity;
    }

    /// <summary>
    /// A braking zone of the brake trainer ended (BrakeTrainer.ZoneFinished). The caller sends it only while Jack does not count
    /// down; here it becomes a line, or nothing. Returns the key queued, or null.
    /// </summary>
    public string? BrakeZoneDone(BrakeZoneResult zone)
    {
        if (_mode != CoachMode.Technique || _map is not { Provisional: false } map || _trace == null) return null;
        if (IsFocusPart(zone.Turn) || map.TurnByNumber(zone.Turn) is not { } turn) return null;
        var verdict = zone.Verdict;
        var before = _brakeLast.GetValueOrDefault(zone.Turn, BrakeZoneVerdict.None);
        _brakeLast[zone.Turn] = verdict;
        if (verdict == BrakeZoneVerdict.None) return null;
        if (_clock - _brakeTalkAt < (verdict == BrakeZoneVerdict.Good ? BrakePraiseGap : BrakeTalkGap)) return null;

        int lap = _trace.LapIndex;
        bool better = verdict == BrakeZoneVerdict.Good && before is not (BrakeZoneVerdict.None or BrakeZoneVerdict.Good);
        if (!better && _brakeSaid.TryGetValue(zone.Turn, out var said) && said.Verdict == verdict
            && lap - said.Lap < BrakeTalkRepeatLaps) return null;

        var turnRef = new TurnRef(turn, map, Short: true);
        var percent = new Percent(MathF.Round(zone.Peak * 20f) * 5f);
        var msg = new CoachMessage { Priority = 5, Topic = BrakeTalkTopic, MaxDelay = BrakeTalkLife, About = turnRef };
        string key = verdict switch
        {
            BrakeZoneVerdict.Good => better ? "cc_bt_better" : "cc_bt_good",
            BrakeZoneVerdict.Early => "cc_bt_early",
            BrakeZoneVerdict.Late => "cc_bt_late",
            BrakeZoneVerdict.Soft => "cc_bt_soft",
            BrakeZoneVerdict.Hard => "cc_bt_hard",
            BrakeZoneVerdict.ReleaseEarly => "cc_bt_release_early",
            _ => "cc_bt_release_late",
        };
        switch (verdict)
        {
            case BrakeZoneVerdict.Good: msg.Add(key, turnRef, new Percent(MathF.Round(zone.Score * 100f))); break;
            case BrakeZoneVerdict.Early: msg.Add(key, turnRef, new Meters(zone.EarlyMetres ?? 0f)); break;
            case BrakeZoneVerdict.Late: msg.Add(key, turnRef, new Meters(zone.LateMetres ?? 0f)); break;
            case BrakeZoneVerdict.Soft or BrakeZoneVerdict.Hard: msg.Add(key, turnRef, percent); break;
            default: msg.Add(key, turnRef); break;
        }
        Enqueue(msg);
        _brakeSaid[zone.Turn] = (verdict, lap);
        _brakeTalkAt = _clock;
        _out.Log($"brake zone T{zone.Turn}: {verdict} ({zone.Score * 100:F0}% green, early {zone.EarlyMetres:F0} late {zone.LateMetres:F0}, "
                 + $"peak -{zone.PeakUnder:P0}/+{zone.PeakOver:P0}, bleed -{zone.BleedUnder:P0}/+{zone.BleedOver:P0}) -> {key}");
        return key;
    }
}
