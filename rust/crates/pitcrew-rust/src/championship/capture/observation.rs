use super::{copy_season, driver_ref, recognised_round};
use pitcrew_core::{
    championship::{ChampionshipStartObservation, ChampionshipStartParticipant, SeasonState},
    models::{GameState, RaceState, TelemetryData},
};
use pitcrew_services::storage::dotnet::DateTime;
use std::collections::BTreeSet;

#[derive(Default)]
pub(super) struct Start {
    before: Option<ChampionshipStartObservation>,
    pub recorded: Option<ChampionshipStartObservation>,
}

fn participants(state: &SeasonState, frame: &TelemetryData) -> Vec<ChampionshipStartParticipant> {
    frame
        .participants
        .iter()
        .map(|p| ChampionshipStartParticipant {
            name: p.name.clone(),
            position: p.race_position,
            is_active: p.is_active,
            race_state: race_label(p.race_state).to_owned(),
            driver_ref: driver_ref(state, &p.name, &frame.player_name),
        })
        .collect()
}

fn complete(reported: i32, rows: &[ChampionshipStartParticipant]) -> bool {
    reported > 0
        && reported as usize == rows.len()
        && rows.iter().all(|p| {
            p.is_active && !p.name.trim().is_empty() && (1..=reported).contains(&p.position)
        })
        && rows
            .iter()
            .map(|p| p.position)
            .collect::<BTreeSet<_>>()
            .len()
            == rows.len()
}

impl Start {
    pub fn observe(&mut self, state: &SeasonState, game: &str, id: i32, frame: &TelemetryData) {
        if frame.viewing_other_car
            || frame.game_state != GameState::IngamePlaying
            || !matches!(frame.race_state, RaceState::NotStarted | RaceState::Racing)
        {
            return;
        }
        if frame.race_state == RaceState::Racing && self.before.is_none() {
            return;
        }
        let (round, _) = recognised_round(state, &frame.track_name, &frame.track_variation);
        let same = |o: &ChampionshipStartObservation| {
            o.season_id == state.season_id
                && o.local_session_id == id
                && o.round_number == round
                && o.game == game
                && o.track == frame.track_name
                && o.variation == frame.track_variation
                && o.car_class == frame.car_class
                && o.player_name == frame.player_name
        };
        if frame.race_state == RaceState::NotStarted {
            self.recorded = None;
            if self.before.as_ref().is_some_and(|o| {
                same(o)
                    && o.before_reported_count == frame.num_participants
                    && o.before.len() == frame.participants.len()
                    && o.before.iter().zip(&frame.participants).all(|(a, b)| {
                        a.name == b.name
                            && a.position == b.race_position
                            && a.is_active == b.is_active
                            && a.race_state == race_label(b.race_state)
                    })
            }) {
                return;
            }
            let rows = participants(state, frame);
            self.before = Some(ChampionshipStartObservation {
                season_id: state.season_id.clone(),
                round_number: round,
                local_session_id: id,
                game: game.into(),
                track: frame.track_name.clone(),
                variation: frame.track_variation.clone(),
                car_class: frame.car_class.clone(),
                player_name: frame.player_name.clone(),
                observed_utc: DateTime::utc_now().to_o(),
                before_reported_count: frame.num_participants,
                before_frame_complete: complete(frame.num_participants, &rows),
                before: rows,
                season_at_observation: Some(copy_season(state)),
                ..Default::default()
            });
        } else if let Some(mut o) = self.before.take().filter(same) {
            o.racing_reported_count = frame.num_participants;
            o.racing = participants(state, frame);
            o.racing_frame_complete = complete(frame.num_participants, &o.racing);
            let before: BTreeSet<_> = o
                .before
                .iter()
                .filter_map(|p| p.driver_ref.as_deref())
                .collect();
            let after: BTreeSet<_> = o
                .racing
                .iter()
                .filter_map(|p| p.driver_ref.as_deref())
                .collect();
            o.same_mapped_field = o.before_frame_complete
                && o.racing_frame_complete
                && before.len() == o.before.len()
                && after.len() == o.racing.len()
                && before == after;
            let expected: BTreeSet<_> = state
                .drivers
                .iter()
                .map(|d| d.id().to_string())
                .chain(std::iter::once("player".into()))
                .collect();
            o.matches_championship_field = o.same_mapped_field
                && after
                    .iter()
                    .copied()
                    .eq(expected.iter().map(String::as_str));
            self.recorded = Some(o);
        }
    }
}

fn race_label(state: RaceState) -> &'static str {
    match state {
        RaceState::Invalid => "Invalid",
        RaceState::NotStarted => "NotStarted",
        RaceState::Racing => "Racing",
        RaceState::Finished => "Finished",
        RaceState::Disqualified => "Disqualified",
        RaceState::Retired => "Retired",
        RaceState::DNF => "DNF",
    }
}
