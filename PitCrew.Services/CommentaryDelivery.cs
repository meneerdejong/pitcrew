namespace PitCrewSharp.Services;

/// <summary>
/// Fred's delivery follows the event, rather than the punctuation in a translated line. A decisive moment gets a little
/// more pace; a story has room to breathe. This changes synthesis speed only, keeping the selected voice and pitch.
/// Jack is businesslike in his advice and lively in his praise (the owner, 29 October 2026): his compliments get a little
/// pace too. Carlo and the spotter keep theirs: technical calls are said evenly.
/// </summary>
public static class CommentaryDelivery
{
    public static float SpeedMultiplier(string? voice, string? trigger) => voice switch
    {
        "Fred" => SpeedMultiplier(trigger),
        "Jack" when trigger != null && JackPraise.Contains(trigger) => 1.06f,
        _ => 1f,
    };

    public static float SpeedMultiplier(string? trigger) => trigger switch
    {
        "race_start" or "lead_change" or "race_win" or "class_win" or "final_lap" or "player_finish_win" => 1.10f,
        "overtake" or "battle" or "collision_major" or "incident_crash" or "spin" or "fastest_lap" or "provisional_pole" => 1.05f,
        { } t when t.StartsWith("history_", StringComparison.Ordinal)
                   || t.StartsWith("record_", StringComparison.Ordinal)
                   || t.StartsWith("banter_", StringComparison.Ordinal)
                   || t.StartsWith("mem_", StringComparison.Ordinal)
                   || t.StartsWith("story_", StringComparison.Ordinal)
                   || t.StartsWith("endurance_", StringComparison.Ordinal) => 0.94f,
        _ => 1f,
    };

    /// <summary>Jack's compliments: a personal best, a fault fixed, a clean pass. His corrections are not in it.</summary>
    private static readonly HashSet<string> JackPraise = new(StringComparer.Ordinal)
    {
        "personal_best", "corner_improved", "lap_consistency_good", "oversteer_improved", "understeer_improved",
        "lockup_improved", "coasting_improved", "clean_driving", "lap_time_improving", "cc_fixed", "rc_position_gained",
        "rc_best_lap", "rc_pulling_away", "rc_position_battle", "traffic_clean", "traffic_passed", "talk_happy",
        "rally_stage_best",
    };
}
