//! The local two-pane championship view from MainWindow.Championship.Windows.cs.
//! Available to guests and offline drivers without contacting the server.
use super::{look, vehicle_classes, white, Snapshot, TEAL, YELLOW};
use eframe::egui;
use pitcrew_core::championship::{ChampionshipRoundResult, SeasonRound, SeasonState};
use pitcrew_services::phrases::L;

pub(super) struct Standing<'a> {
    pub name: &'a str,
    pub points: i32,
    wins: i32,
    podiums: i32,
    player: bool,
}

impl Standing<'_> {
    pub fn display(&self) -> String {
        if self.player && self.name.trim().is_empty() {
            L::get("ui.circuit.player_me")
        } else {
            self.name.to_owned()
        }
    }
}

pub(super) fn standings(s: &SeasonState) -> Vec<Standing<'_>> {
    let mut rows: Vec<_> = s
        .drivers
        .iter()
        .map(|d| Standing {
            name: d.name(),
            points: d.championship_points(),
            wins: d.race_wins(),
            podiums: d.podiums(),
            player: false,
        })
        .collect();
    rows.push(Standing {
        name: &s.player.name,
        points: s.player.championship_points,
        wins: s.player.wins,
        podiums: s.player.podiums,
        player: true,
    });
    rows.sort_by(|a, b| {
        (b.points, b.wins, b.podiums)
            .cmp(&(a.points, a.wins, a.podiums))
            .then_with(|| a.name.to_lowercase().cmp(&b.name.to_lowercase()))
    });
    rows
}

fn class_name(s: &SeasonState) -> &str {
    vehicle_classes::find_by_file_name(&s.vehicle_class_name)
        .map_or(&s.vehicle_class_name, |c| c.display_name)
}

fn caption(round: &SeasonRound) -> String {
    let track = round.track_display();
    let track = if track.trim().is_empty() {
        "—"
    } else {
        track.as_str()
    };
    let mark = if round.completed { " ✓" } else { "" };
    format!(
        "{} {} · {track}{mark}",
        L::get("x.round"),
        round.round_number
    )
}

pub(super) fn tree(ui: &mut egui::Ui, saved: Option<&Snapshot>, selected: &mut Option<i32>) {
    let Some(s) = saved.map(|snapshot| &snapshot.state) else {
        look::label(ui, L::get("ui.champ.generate_first"), 11., look::normal());
        return;
    };
    let name = look::text(class_name(s), 12., YELLOW).strong();
    ui.selectable_value(selected, None, name);
    ui.indent("champ-local-rounds", |ui| {
        for round in &s.calendar {
            let text = look::text(
                caption(round),
                11.,
                if round.completed {
                    look::normal()
                } else {
                    look::muted()
                },
            );
            ui.selectable_value(selected, Some(round.round_number), text);
        }
    });
}

fn results(s: &SeasonState, number: i32) -> Vec<&ChampionshipRoundResult> {
    let Some(saved) = s
        .pending_rounds
        .iter()
        .rev()
        .find(|r| r.round_number == number && r.season_id == s.season_id)
    else {
        return vec![];
    };
    let mut entries: Vec<_> = saved.results.iter().collect();
    entries.sort_by_key(|r| r.position);
    entries
}

fn row(ui: &mut egui::Ui, grid: &look::Grid, index: usize, values: &[String], player: bool) {
    let colour = if player { TEAL } else { look::normal() };
    grid.row(ui, look::Grid::stripe(index), |ui, i| {
        let text = look::text(&values[i], 11., colour);
        ui.add(egui::Label::new(text).truncate())
            .on_hover_text(&values[i]);
    });
}

pub(super) fn details(ui: &mut egui::Ui, saved: Option<&Snapshot>, selected: Option<i32>) {
    let Some(s) = saved.map(|snapshot| &snapshot.state) else {
        look::bold(ui, L::get("x.championship"), 12., YELLOW);
        look::label(ui, L::get("ui.champ.pick_class_hint"), 11., look::normal());
        return;
    };
    if let Some(round) = s.calendar.iter().find(|r| Some(r.round_number) == selected) {
        look::bold(ui, caption(round), 12., YELLOW);
        let entries = results(s, round.round_number);
        if entries.is_empty() {
            look::label(ui, L::get("ui.bet.no_result"), 11., white(0x90));
            return;
        }
        let grid = look::Grid {
            widths: vec![None, Some(68.)],
            height: 20.,
        };
        grid.header(
            ui,
            &["ui.bet.col_driver", "ui.bet.col_points"].map(|k| (L::get(k), None)),
        );
        for (i, r) in entries.into_iter().enumerate() {
            let score = if r.dnf {
                L::get("ui.bet.col_dnf")
            } else {
                r.points_awarded
                    .map_or_else(|| "—".into(), |v| v.to_string())
            };
            row(
                ui,
                &grid,
                i,
                &[format!("{}. {}", r.position, r.name), score],
                r.driver_ref == "player",
            );
        }
        return;
    }
    look::bold(ui, class_name(s), 12., YELLOW);
    let num = ((ui.available_width() - 90.) / 3.).clamp(34., 72.);
    let grid = look::Grid {
        widths: vec![None, Some(num), Some(num), Some(num)],
        height: 20.,
    };
    grid.header(
        ui,
        &[
            "ui.bet.col_driver",
            "ui.bet.col_points",
            "ui.bet.col_wins",
            "ui.bet.col_podiums",
        ]
        .map(|k| {
            let label = L::get(k);
            (label.clone(), Some(label))
        }),
    );
    for (i, r) in standings(s).into_iter().enumerate() {
        row(
            ui,
            &grid,
            i,
            &[
                format!("{}. {}", i + 1, r.display()),
                r.points.to_string(),
                r.wins.to_string(),
                r.podiums.to_string(),
            ],
            r.player,
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::{
        capture::tests::{fixture, race},
        empty_calendar, ChampionshipPage, RaceCapture,
    };
    use pitcrew_core::models::RaceState;
    use pitcrew_services::api::PitCrewApiClient;
    use std::sync::Arc;

    fn render(page: &mut ChampionshipPage, width: f32) -> Vec<String> {
        let api = Arc::new(PitCrewApiClient::new());
        let frame = egui::Context::default().run(
            egui::RawInput {
                screen_rect: Some(egui::Rect::from_min_size(
                    egui::Pos2::ZERO,
                    egui::vec2(width, 700.),
                )),
                ..Default::default()
            },
            |ctx| {
                egui::CentralPanel::default().show(ctx, |ui| page.standings(ui, &api));
            },
        );
        frame
            .shapes
            .iter()
            .filter_map(|s| match &s.shape {
                egui::Shape::Text(t) => Some(t.galley.text().to_owned()),
                _ => None,
            })
            .collect()
    }

    #[test]
    fn guest_can_see_the_player_in_standings_and_the_results_of_each_race() {
        let temp = tempfile::tempdir().unwrap();
        let initial = fixture(temp.path());
        let mut capture = RaceCapture::for_profile(temp.path().into());
        capture
            .frame(
                "AMS2",
                42,
                &race(&initial, "Hockenheim_GP", RaceState::Finished),
            )
            .unwrap();
        let mut page = ChampionshipPage::for_profile(temp.path().into());
        page.refresh();
        let s = &page.saved.as_ref().unwrap().state;
        let rows = standings(s);
        assert!(rows[0].player);
        assert_eq!(rows[0].points, 25);
        let entries = results(s, 1);
        assert_eq!(entries.len(), 3);
        assert_eq!(entries[0].driver_ref, "player");
        for width in [560., 1024.] {
            page.local_round = None;
            let table = render(&mut page, width);
            assert!(table.iter().any(|t| t == "1. Test racer"), "{table:?}");
            assert!(table.iter().any(|t| t == "25"));
            assert!(table.contains(&L::get("ui.bet.col_wins")));
            page.local_round = Some(1);
            let result = render(&mut page, width);
            assert!(result.iter().any(|t| t == "1. Test racer"));
            assert!(result.iter().any(|t| t == "25"));
            assert!(!result.contains(&L::get("ui.bet.col_wins")));
            page.local_round = Some(2);
            assert!(render(&mut page, width).contains(&L::get("ui.bet.no_result")));
        }
        let mut capture = RaceCapture::for_profile(temp.path().into());
        capture
            .frame(
                "AMS2",
                43,
                &race(&initial, "OultonPark_Classic", RaceState::Finished),
            )
            .unwrap();
        page.refresh();
        assert_eq!(
            page.default_status(),
            L::get_args(
                "ui.champ.season_finished",
                &[2.into(), "Test racer".into(), 50.into()]
            )
        );
        assert_eq!(page.local_round, Some(2));
        page.select(fixture(temp.path()));
        assert!(page.local_round.is_none());
    }

    #[test]
    fn long_calendars_survive_edits_and_out_of_order_finishes() {
        let temp = tempfile::tempdir().unwrap();
        let mut start = fixture(temp.path());
        start.state.calendar = empty_calendar(50);
        start.state.calendar[46].completed = true;
        start.state.drivers.truncate(1);
        let mut page = ChampionshipPage::for_profile(temp.path().into());
        page.select(start);
        assert_eq!(page.driver_count(), 1);
        assert_eq!(page.rounds, 50);
        page.rounds_text = "51".into();
        assert!(!page.apply_round_count());
        assert_eq!(page.calendar.len(), 50);
        page.rounds_text = "2".into();
        assert!(page.apply_round_count());
        assert_eq!(page.rounds, 47);
        assert!(page.calendar[46].completed);
        page.rounds_text = "50".into();
        assert!(page.apply_round_count());
        assert_eq!(page.calendar[49].round_number, 50);
    }
}
