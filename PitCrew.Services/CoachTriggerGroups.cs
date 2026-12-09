using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.Services;

/// <summary>
/// The sections of the response-template editor: per coach the triggers by subject (fuel, tyres, corner work, race...), so
/// the list can be read and folded. It used to be one list of 230 raw trigger names per coach in a panel six lines high
/// (15 October: "It's not workable"). The section title is the UI string "ui.coach.group.{key}".
/// </summary>
public static class CoachTriggerGroups
{
    /// <summary>The sections of a coach in the order the editor shows them; a section without triggers is left out.</summary>
    public static IReadOnlyList<string> Order(string coach) => coach switch
    {
        "Jack" => new[] { "session_laps", "technique", "corner_plan", "corner_diag", "corner_feedback", "session_end", "race",
                          "offs", "rally", "drift", "destruction", "quiz", "experiment", "talkback", "other" },
        "Carlo" => new[] { "session_advice", "fuel", "tyres", "brakes", "setup", "strategy", "weather", "spotter", "flags", "damage",
                           "talkback", "other" },
        "Fred" => new[] { "intro", "start", "battles", "times", "pits", "incidents", "flags_weather", "quiet", "finish",
                          "talkback", "other" },
        _ => new[] { "other" },
    };

    /// <summary>Every section key any coach uses (each needs a title in every language).</summary>
    public static IEnumerable<string> AllKeys =>
        new[] { "Jack", "Carlo", "Fred" }.SelectMany(Order).Distinct();

    /// <summary>
    /// The section a trigger belongs in. Carlo has the spotter calls and flags since 30 October 2026 (Max's until 23 October,
    /// then Jack's), Fred has Ed's lines
    /// (still named "..._ed": what used to be Ed's answer, now Fred's second sentence).
    /// </summary>
    public static string Of(string coach, string trigger) => trigger.StartsWith("talk_") ? "talkback" : coach switch
    {
        "Jack" => Jack(trigger),
        "Carlo" => Carlo(trigger),
        "Fred" => Commentary(trigger.EndsWith("_ed") ? trigger[..^3] : trigger),
        _ => "other",
    };

    private static bool Starts(string t, params string[] prefixes) => prefixes.Any(t.StartsWith);

    private static string Jack(string t)
    {
        if (Starts(t, "replay_")) return "technique";
        if (Starts(t, "quiz_")) return "quiz";   // the traffic quiz, Max's until 23 October 2026
        if (Starts(t, "exp_")) return "experiment";   // the proef of the week (CoachingEngine.Experiment)
        if (Starts(t, "cc_cue_", "cc_plan_", "cc_instr_", "cc_map_built", "cc_learning", "cc_focus", "cc_guide_", "cc_ov_",
                "cc_rung_", "cc_review_last", "cc_all_good", "cc_next", "cc_move_on")) return "corner_plan";
        if (Starts(t, "cc_diag_", "cc_rv_", "cc_cause_", "cc_worth", "cc_limit_")) return "corner_diag";   // cc_limit_: against the car's own limit
        if (Starts(t, "cc_wrap_", "cc_last_lap", "mem_wrap_")) return "session_end";
        if (Starts(t, "mem_", "cc_community_")) return "session_laps";   // the memory of earlier sessions here, early in a session
        if (Starts(t, "cc_")) return "corner_feedback";
        if (Starts(t, "rc_", "traffic_")) return "race";
        if (Starts(t, "aw_")) return "offs";
        if (Starts(t, "drift_")) return "drift";
        if (Starts(t, "stunt_", "destruction_")) return "destruction";
        if (Starts(t, "rally_")) return "rally";
        if (Starts(t, "session_", "startup", "qualify_", "lap_", "personal_best", "jack_")) return "session_laps";
        if (Starts(t, "wheel_lockup", "oversteer_", "understeer_", "balance_", "coasting_", "lockup_", "wet_", "clean_driving",
                "corner_", "ffb_")) return "technique";
        return "other";
    }

    private static string Carlo(string t)
    {
        if (Starts(t, "replay_")) return "setup";
        if (Starts(t, "spot_")) return "spotter";
        if (Starts(t, "aw_")) return "flags";
        if (Starts(t, "fuel_", "race_fuel_", "ce_fuel_", "ce_practice_", "ce_final_push", "ce_stay_out_", "hybrid_")) return "fuel";
        if (Starts(t, "weather_", "wet_", "ce_forecast_", "ce_rain_", "ce_drying")) return "weather";
        if (Starts(t, "ch_mandatory_", "ch_pit_window_")) return "strategy";
        if (Starts(t, "damage", "collision_")) return "damage";
        if (Starts(t, "ch_", "rally_car_")) return "damage";
        if (Starts(t, "tyres_rear_setup", "tyres_front_setup")) return "setup";
        if (Starts(t, "tyre", "race_tyre_")) return "tyres";
        if (Starts(t, "brake_ducts_", "ffb_")) return "setup";   // the wheel's force feedback: Carlo since 28 October 2026
        if (Starts(t, "brake_")) return "brakes";
        if (Starts(t, "pit_setup_", "stint_setup_", "ce_setup_", "ce_test_", "ce_change", "ce_still", "ce_next_step", "ce_ok_", "ce_incar", "ce_grip_",
                "ce_why_", "ce_do_", "ce_now_at", "oversteer_", "understeer_", "suspension_", "setup_analysis")) return "setup";
        if (Starts(t, "ce_", "pit_")) return "strategy";
        if (Starts(t, "session_", "rally_intro", "destruction_intro", "carlo_", "mem_carlo_")) return "session_advice";
        return "other";
    }

    private static string Commentary(string t)
    {
        if (Starts(t, "replay_")) return "quiet";
        if (Starts(t, "endurance_", "call_")) return "quiet";   // the race's story: Fred's call (RaceCommentary.Story)
        if (Starts(t, "intro_", "session_intro", "race_intro", "qualify_intro", "timetrial_intro", "practice_intro",
                "session_start")) return "intro";
        if (Starts(t, "race_start", "lap_one", "start_")) return "start";
        if (Starts(t, "final_lap", "race_win", "race_wrap", "podium", "player_finish", "session_end", "class_win")) return "finish";
        if (Starts(t, "pit_", "driver_pitting")) return "pits";
        if (Starts(t, "flag_", "rain_", "weather_")) return "flags_weather";
        if (Starts(t, "history_", "record_", "banter_", "mem_")) return "quiet";
        if (Starts(t, "incident", "collision_", "wall_contact", "off_track", "stall", "quali_incident", "retired",
                "driver_retired", "track_limits", "race_director", "driver_disconnected")) return "incidents";
        if (Starts(t, "fastest_lap", "personal_best", "provisional_pole", "timesheet_", "race_update", "player_update",
                "fast_lap", "improvement", "clean_stint", "race_halfway", "laps_to_go", "minutes_to_go")) return "times";
        if (Starts(t, "overtake", "battle", "lead_", "position_", "player_charge", "player_slide", "gap_closing",
                "pressure_behind", "mover")) return "battles";
        return "other";
    }
}
