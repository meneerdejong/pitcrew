//! Port of `CoachTriggerGroups.cs`: the sections of the response-template editor. Per coach the triggers by subject
//! (fuel, tyres, corner work, race...), so the list can be read and folded. The section title is the UI string
//! "ui.coach.group.{key}".

/// The sections of a coach in the order the editor shows them; a section without triggers is left out.
pub fn order(coach: &str) -> &'static [&'static str] {
    match coach {
        "Jack" => &[
            "session_laps", "technique", "corner_plan", "corner_diag", "corner_feedback", "session_end", "race", "offs", "rally",
            "drift", "destruction", "quiz", "experiment", "talkback", "other",
        ],
        "Carlo" => &[
            "session_advice", "fuel", "tyres", "brakes", "setup", "strategy", "weather", "spotter", "flags", "damage", "talkback",
            "other",
        ],
        "Fred" => &[
            "intro", "start", "battles", "times", "pits", "incidents", "flags_weather", "quiet", "finish", "talkback", "other",
        ],
        _ => &["other"],
    }
}

/// Every section key any coach uses (each needs a title in every language).
pub fn all_keys() -> Vec<&'static str> {
    let mut keys: Vec<&'static str> = Vec::new();
    for coach in ["Jack", "Carlo", "Fred"] {
        for key in order(coach) {
            if !keys.contains(key) {
                keys.push(key);
            }
        }
    }
    keys
}

/// The section a trigger belongs in. Carlo has the spotter calls and flags since 30 October 2026 (Max's until 23
/// October, then Jack's), Fred has Ed's lines (still named "..._ed": what used to be Ed's answer, now Fred's second
/// sentence).
pub fn of(coach: &str, trigger: &str) -> &'static str {
    if trigger.starts_with("talk_") {
        return "talkback";
    }
    match coach {
        "Jack" => jack(trigger),
        "Carlo" => carlo(trigger),
        "Fred" => commentary(trigger.strip_suffix("_ed").unwrap_or(trigger)),
        _ => "other",
    }
}

fn starts(t: &str, prefixes: &[&str]) -> bool {
    prefixes.iter().any(|p| t.starts_with(p))
}

fn jack(t: &str) -> &'static str {
    if starts(t, &["replay_"]) {
        return "technique";
    }
    if starts(t, &["quiz_"]) {
        return "quiz"; // the traffic quiz, Max's until 23 October 2026
    }
    if starts(t, &["exp_"]) {
        return "experiment"; // the proef of the week (CoachingEngine.Experiment)
    }
    if starts(
        t,
        &[
            "cc_cue_", "cc_plan_", "cc_instr_", "cc_map_built", "cc_learning", "cc_focus", "cc_guide_", "cc_ov_", "cc_rung_",
            "cc_review_last", "cc_all_good", "cc_next", "cc_move_on",
        ],
    ) {
        return "corner_plan";
    }
    if starts(t, &["cc_diag_", "cc_rv_", "cc_cause_", "cc_worth", "cc_limit_"]) {
        return "corner_diag"; // cc_limit_: against the car's own limit
    }
    if starts(t, &["cc_wrap_", "cc_last_lap", "mem_wrap_"]) {
        return "session_end";
    }
    if starts(t, &["mem_", "cc_community_"]) {
        return "session_laps"; // the memory of earlier sessions here, early in a session
    }
    if starts(t, &["cc_"]) {
        return "corner_feedback";
    }
    if starts(t, &["rc_", "traffic_"]) {
        return "race";
    }
    if starts(t, &["aw_"]) {
        return "offs";
    }
    if starts(t, &["drift_"]) {
        return "drift";
    }
    if starts(t, &["stunt_", "destruction_"]) {
        return "destruction";
    }
    if starts(t, &["rally_"]) {
        return "rally";
    }
    if starts(t, &["session_", "startup", "qualify_", "lap_", "personal_best", "jack_"]) {
        return "session_laps";
    }
    if starts(
        t,
        &[
            "wheel_lockup", "oversteer_", "understeer_", "balance_", "coasting_", "lockup_", "wet_", "clean_driving", "corner_",
            "ffb_",
        ],
    ) {
        return "technique";
    }
    "other"
}

fn carlo(t: &str) -> &'static str {
    if starts(t, &["replay_"]) {
        return "setup";
    }
    if starts(t, &["spot_"]) {
        return "spotter";
    }
    if starts(t, &["aw_"]) {
        return "flags";
    }
    if starts(t, &["fuel_", "race_fuel_", "ce_fuel_", "ce_practice_", "ce_final_push", "ce_stay_out_", "hybrid_"]) {
        return "fuel";
    }
    if starts(t, &["weather_", "wet_", "ce_forecast_", "ce_rain_", "ce_drying"]) {
        return "weather";
    }
    if starts(t, &["ch_mandatory_", "ch_pit_window_"]) {
        return "strategy";
    }
    if starts(t, &["damage", "collision_"]) {
        return "damage";
    }
    if starts(t, &["ch_", "rally_car_"]) {
        return "damage";
    }
    if starts(t, &["tyres_rear_setup", "tyres_front_setup"]) {
        return "setup";
    }
    if starts(t, &["tyre", "race_tyre_"]) {
        return "tyres";
    }
    if starts(t, &["brake_ducts_", "ffb_"]) {
        return "setup"; // the wheel's force feedback: Carlo since 28 October 2026
    }
    if starts(t, &["brake_"]) {
        return "brakes";
    }
    if starts(
        t,
        &[
            "pit_setup_", "stint_setup_", "ce_setup_", "ce_test_", "ce_change", "ce_still", "ce_next_step", "ce_ok_", "ce_incar", "ce_grip_",
            "ce_why_", "ce_do_", "ce_now_at", "oversteer_", "understeer_", "suspension_", "setup_analysis",
        ],
    ) {
        return "setup";
    }
    if starts(t, &["ce_", "pit_"]) {
        return "strategy";
    }
    if starts(t, &["session_", "rally_intro", "destruction_intro", "carlo_", "mem_carlo_"]) {
        return "session_advice";
    }
    "other"
}

fn commentary(t: &str) -> &'static str {
    if starts(t, &["replay_"]) {
        return "quiet";
    }
    if starts(t, &["endurance_", "call_"]) {
        return "quiet"; // the race's story: Fred's call (RaceCommentary.Story)
    }
    if starts(
        t,
        &["intro_", "session_intro", "race_intro", "qualify_intro", "timetrial_intro", "practice_intro", "session_start"],
    ) {
        return "intro";
    }
    if starts(t, &["race_start", "lap_one", "start_"]) {
        return "start";
    }
    if starts(t, &["final_lap", "race_win", "race_wrap", "podium", "player_finish", "session_end", "class_win"]) {
        return "finish";
    }
    if starts(t, &["pit_", "driver_pitting"]) {
        return "pits";
    }
    if starts(t, &["flag_", "rain_", "weather_"]) {
        return "flags_weather";
    }
    if starts(t, &["history_", "record_", "banter_", "mem_"]) {
        return "quiet";
    }
    if starts(
        t,
        &[
            "incident", "collision_", "wall_contact", "off_track", "stall", "quali_incident", "retired", "driver_retired",
            "track_limits", "race_director", "driver_disconnected",
        ],
    ) {
        return "incidents";
    }
    if starts(
        t,
        &[
            "fastest_lap", "personal_best", "provisional_pole", "timesheet_", "race_update", "player_update", "fast_lap",
            "improvement", "clean_stint", "race_halfway", "laps_to_go", "minutes_to_go",
        ],
    ) {
        return "times";
    }
    if starts(
        t,
        &[
            "overtake", "battle", "lead_", "position_", "player_charge", "player_slide", "gap_closing", "pressure_behind",
            "mover",
        ],
    ) {
        return "battles";
    }
    "other"
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_trigger_lands_in_its_section() {
        assert_eq!(of("Jack", "cc_cue_brake"), "corner_plan");
        assert_eq!(of("Jack", "mem_wrap_best"), "session_end");
        assert_eq!(of("Jack", "mem_last_time"), "session_laps");
        assert_eq!(of("Carlo", "aw_flag_yellow"), "flags");
        assert_eq!(of("Carlo", "ch_pit_window_open"), "strategy");
        assert_eq!(of("Carlo", "ch_puncture"), "damage");
        assert_eq!(of("Fred", "overtake_ed"), "battles");
        assert_eq!(of("Fred", "talk_hello"), "talkback");
        assert_eq!(of("Nobody", "fuel_low"), "other");
        assert_eq!(order("Nobody"), ["other"]);
        assert!(all_keys().contains(&"spotter") && all_keys().iter().filter(|k| **k == "other").count() == 1);
    }
}
