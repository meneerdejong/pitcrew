use super::Drive;
use pitcrew_core::coaching::{TalkBack, TalkBackAsk as Ask};

impl Drive<'_> {
    pub(crate) fn ai_reply(&mut self,coach:&str,text:&str)->bool{
        let accepted=self.coach.say_answer(text,coach);
        self.collect_events();
        accepted
    }
    pub(crate) fn ai_snapshot(&self)->crate::desktop::radio_ai::Live{
        let field=pitcrew_services::joins::analysis_users::field_cars(&self.field.field());
        let gaps=field.windows(2).filter_map(|pair|self.field.gap_between(&pair[0].name,&pair[1].name)
          .map(|gap|(pair[0].name.clone(),pair[1].name.clone(),gap))).collect();
        crate::desktop::radio_ai::Live{session:self.session_id(),strategy:self.engineering.live.snapshot.as_deref().cloned(),
           field,lines:self.recent.iter().cloned().collect(),gaps}
    }
    /// Dispatch an explicit driver question through the live rule-based responders.
    pub fn driver_request(&mut self, heard: &str, language: &str) -> Option<(String, String)> {
        let request = TalkBack::understand(heard, language)?;
        let ask = request.ask;
        let named = request.coach.as_str();
        let last = self
            .recent
            .back()
            .map(|line|line.coach.as_str())
            .unwrap_or_default();
        if ask == Ask::RaceStatus
            || (matches!(ask, Ask::Leader | Ask::FastestLap) && named == "Fred")
        {
            self.coach.ask_fred(&request);
        } else if TalkBack::for_jack(ask) && ask != Ask::Gear {
            self.coach.ask_jack(&request);
        } else if ask == Ask::MuteThat {
            self.coach.mute_last(named);
        } else if TalkBack::is_reaction(ask) {
            self.coach.react(&request, last);
        } else if request.for_carlo() {
            self.coach.answer_question(ask);
        } else {
            match ask {
                Ask::SetupFact => {
                    self.coach.tell_setup(request.setup.as_ref()?);
                }
                Ask::RaceInfo => {
                    let facts = request.race.as_ref()?;
                    self.engineering.change_spoken(self.store, facts);
                    self.engineering.apply(&mut self.coach);
                    self.coach.confirm_race_info(facts);
                }
                Ask::Corner | Ask::Traffic | Ask::NoTraffic | Ask::Gear => {
                    self.coach.tell_jack(&request);
                }
                Ask::Repeat => {
                    let item = self
                        .recent
                        .iter()
                        .rev()
                        .find(|line| named.is_empty() || named == line.coach)?;
                    self.coach.say_again(&item.coach,&item.text);
                }
                Ask::Quiet => {
                    let all = ["Jack", "Carlo", "Fred"];
                    let who = if request.everyone {
                        &all[..]
                    } else if !named.is_empty() {
                        std::slice::from_ref(&named)
                    } else if !last.is_empty() {
                        std::slice::from_ref(&last)
                    } else {
                        &all
                    };
                    self.coach.set_quiet(who, true);
                }
                Ask::TalkAgain => {
                    let coaches = self.coach.quiet_coaches();
                    let who: Vec<&str> = if !named.is_empty() && !request.everyone {
                        vec![named]
                    } else {
                        coaches.iter().map(String::as_str).collect()
                    };
                    if who.is_empty() {
                        return None;
                    }
                    self.coach.set_quiet(&who, false);
                }
                _ => return None,
            }
        }
        self.collect_events()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use pitcrew_core::models::{GameState, RaceState, SessionState, TelemetryData};
    use pitcrew_services::storage::LocalTelemetryStore;
    use std::sync::Arc;

    #[test]
    fn live_questions_reach_the_named_coach_and_keep_repeat_and_quiet_context() {
        let root = tempfile::tempdir().unwrap();
        let store = Arc::new(LocalTelemetryStore::new());
        assert!(store.initialize(root.path().to_str()));
        let responses = crate::resources::initialize_text(root.path()).unwrap();
        let mut drive = Drive::new("Automobilista 2", &store, responses);
        let frame = TelemetryData {
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Race,
            race_state: RaceState::Racing,
            track_name: "Fixture".into(),
            car_name: "Fixture GT".into(),
            track_length: 2000.,
            current_lap: 2,
            speed: 30.,
            fuel_level: 0.6,
            fuel_capacity: 100.,
            ..Default::default()
        };
        drive.tick(&frame);
        let answer = drive
            .driver_request("Carlo, how much fuel do I have left?", "en")
            .unwrap();
        assert_eq!(answer.0, "Carlo");
        assert!(!answer.1.is_empty());
        assert_eq!(
            drive.driver_request("Carlo, repeat that", "en"),
            Some(answer)
        );
        let jack = drive.driver_request("Jack, quiet for a lap", "en").unwrap();
        assert_eq!(jack.0, "Jack");
        assert!(drive.coach.is_quiet("Jack"));
        let again = drive
            .driver_request("Jack, you can talk again", "en")
            .unwrap();
        assert_eq!(again.0, "Jack");
        assert!(!drive.coach.is_quiet("Jack"));
        assert!(drive
            .driver_request("blue bananas under a bookshelf", "en")
            .is_none());
    }
}
