//! Port of `CommentaryDelivery.cs`.
//!
//! Fred's delivery follows the event, rather than the punctuation in a translated line. A decisive moment gets a
//! little more pace; a story has room to breathe. This changes synthesis speed only, keeping the selected voice and
//! pitch. Jack is businesslike in his advice and lively in his praise: his compliments get a little pace too. Carlo
//! and the spotter keep theirs: technical calls are said evenly.

/// Jack's compliments: a personal best, a fault fixed, a clean pass. His corrections are not in it.
const JACK_PRAISE: [&str; 18] = [
    "personal_best",
    "corner_improved",
    "lap_consistency_good",
    "oversteer_improved",
    "understeer_improved",
    "lockup_improved",
    "coasting_improved",
    "clean_driving",
    "lap_time_improving",
    "cc_fixed",
    "rc_position_gained",
    "rc_best_lap",
    "rc_pulling_away",
    "rc_position_battle",
    "traffic_clean",
    "traffic_passed",
    "talk_happy",
    "rally_stage_best",
];

pub struct CommentaryDelivery;

impl CommentaryDelivery {
    /// `SpeedMultiplier(voice, trigger)`: how much quicker or slower this voice says this line.
    pub fn speed_multiplier_for(voice: Option<&str>, trigger: Option<&str>) -> f32 {
        match voice {
            Some("Fred") => Self::speed_multiplier(trigger),
            Some("Jack") if trigger.is_some_and(|t| JACK_PRAISE.contains(&t)) => 1.06,
            _ => 1.0,
        }
    }

    /// `SpeedMultiplier(trigger)`: Fred's pace for this line.
    pub fn speed_multiplier(trigger: Option<&str>) -> f32 {
        match trigger {
            Some(
                "race_start" | "lead_change" | "race_win" | "class_win" | "final_lap"
                | "player_finish_win",
            ) => 1.10,
            Some(
                "overtake" | "battle" | "collision_major" | "incident_crash" | "spin"
                | "fastest_lap" | "provisional_pole",
            ) => 1.05,
            Some(t)
                if [
                    "history_",
                    "record_",
                    "banter_",
                    "mem_",
                    "story_",
                    "endurance_",
                ]
                .iter()
                .any(|p| t.starts_with(p)) =>
            {
                0.94
            }
            _ => 1.0,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_pace_follows_the_event() {
        assert_eq!(CommentaryDelivery::speed_multiplier(Some("race_win")), 1.10);
        assert_eq!(CommentaryDelivery::speed_multiplier(Some("overtake")), 1.05);
        assert_eq!(
            CommentaryDelivery::speed_multiplier(Some("banter_coffee")),
            0.94
        );
        assert_eq!(
            CommentaryDelivery::speed_multiplier(Some("endurance_hour")),
            0.94
        );
        assert_eq!(CommentaryDelivery::speed_multiplier(Some("pit_entry")), 1.0);
        assert_eq!(CommentaryDelivery::speed_multiplier(None), 1.0);
        assert_eq!(
            CommentaryDelivery::speed_multiplier_for(Some("Fred"), Some("final_lap")),
            1.10
        );
        assert_eq!(
            CommentaryDelivery::speed_multiplier_for(Some("Jack"), Some("personal_best")),
            1.06
        );
        assert_eq!(
            CommentaryDelivery::speed_multiplier_for(Some("Jack"), Some("race_win")),
            1.0
        );
        assert_eq!(
            CommentaryDelivery::speed_multiplier_for(Some("Carlo"), Some("personal_best")),
            1.0
        );
        assert_eq!(
            CommentaryDelivery::speed_multiplier_for(None, Some("race_win")),
            1.0
        );
    }
}
