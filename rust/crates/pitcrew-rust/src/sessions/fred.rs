//! FredSessionsForTrack: show all cars on the selected layout and only open
//! a recording (and possibly download telemetry) after a row was clicked.
use super::{
    selection::{CloudRow, TrackItem},
    track_name, SessionInfo, Sessions, SyncLapTime,
};
use crate::engineering::style::{self, RED, TEAL};
use eframe::egui;
use pitcrew_services::phrases::L;
use std::collections::HashMap;

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub(super) enum Pick {
    Local(i32),
    Cloud(i32),
}

pub(crate) struct FredData<'a> {
    pub session: &'a SessionInfo,
    pub server: i32,
    pub laps: &'a [SyncLapTime],
    pub minutes: f32,
    pub crashes: Option<i32>,
}

fn recent<'a>(
    local: &'a [SessionInfo],
    counts: &HashMap<i32, i32>,
    cloud: &'a [CloudRow],
    track: Option<&TrackItem>,
) -> Vec<(Pick, &'a SessionInfo, i32)> {
    let mut rows: Vec<_> = local
        .iter()
        .map(|s| {
            (
                Pick::Local(s.id),
                s,
                counts.get(&s.id).copied().unwrap_or_default(),
            )
        })
        .chain(
            cloud
                .iter()
                .map(|r| (Pick::Cloud(r.session.id), &r.session, r.laps)),
        )
        .filter(|(_, s, _)| track.is_none_or(|t| t.track == s.track))
        .collect();
    if let Some(t) = track.filter(|t| rows.iter().any(|(_, s, _)| t.exact(s))) {
        rows.retain(|(_, s, _)| t.exact(s));
    }
    rows.sort_by_key(|(_, s, _)| std::cmp::Reverse(s.started_at.ticks));
    rows.truncate(20);
    rows
}

impl Sessions {
    pub(crate) fn fred_data(&self) -> Option<FredData<'_>> {
        let session = self.recording()?;
        let detail = self.detail.as_ref()?;
        let minutes = session
            .ended_at
            .as_ref()
            .map(|end| (end.seconds_since(&session.started_at) / 60.) as f32)
            .unwrap_or(detail.duration_minutes);
        Some(FredData {
            session,
            server: detail.server_id,
            laps: &detail.laps,
            minutes,
            crashes: detail.crashes,
        })
    }

    pub(crate) fn fred_commentary(&mut self, ui: &mut egui::Ui, id: i32, use_ai: bool) {
        self.debrief.with_ai(ui, id, "Fred", use_ai);
    }

    pub(super) fn open_fred(&mut self, pick: Pick) {
        let id = match pick {
            Pick::Local(id) => {
                let Some(session) = self.list.iter().find(|r| r.id == id) else {
                    return;
                };
                self.selection.open(&self.list, session)
            }
            Pick::Cloud(id)
                if self.selection.open_cloud(id)
                    || self.selection.latest_server_session() == Some(id) =>
            {
                None
            }
            _ => return,
        };
        self.select(id);
        self.fred_open = Some(pick);
    }

    pub(super) fn keep_fred_selection(&mut self) -> bool {
        let Some(open) = self.fred_open else {
            return false;
        };
        let now = self
            .selected
            .map(Pick::Local)
            .or_else(|| self.selection.latest_server_session().map(Pick::Cloud));
        if Some(open) != now {
            // Importing the selected cloud summary assigns it a new SQLite id.
            self.fred_open = match (open, now) {
                (Pick::Cloud(server), Some(Pick::Local(local)))
                    if self.store.local_session_id_for_server(server) == Some(local) =>
                {
                    now
                }
                _ => None,
            };
        }
        self.fred_open.is_some()
    }

    /// Returns true while the detail view is open.
    pub(crate) fn fred_index(&mut self, ui: &mut egui::Ui) -> bool {
        if self.keep_fred_selection() {
            if !style::link(ui, &L::get("x.back_to_sessions"), TEAL) {
                return true;
            }
            self.fred_open = None;
            self.confirm_delete = None;
        }
        ui.horizontal_wrapped(|ui| {
            ui.label(style::text(L::get("x.fred_ed_your_reports"), 12., RED).strong());
            if ui.button(L::get("x.refresh")).clicked() {
                self.refresh();
            }
        });
        let track = self.selection.track.as_ref();
        let rows = recent(
            &self.list,
            &self.selection.laps,
            self.selection.summaries(),
            track,
        );
        let hint = match (track, rows.is_empty()) {
            (Some(t), true) => L::get_args("ui.fred.no_sessions_track", &[t.caption().into()]),
            (None, true) => L::get("ui.fred.no_sessions"),
            (Some(t), false) => L::get_args("ui.fred.sessions_for_track", &[t.caption().into()]),
            (None, false) => L::get("ui.fred.all_sessions"),
        };
        let mut clicked = None;
        // An older server may only supply the latest id for a track/car.
        if let Some(id) = self
            .selection
            .latest_server_session()
            .filter(|_| rows.is_empty())
        {
            if ui.button(L::get("x.fred_ed_race_report")).clicked() {
                clicked = Some(Pick::Cloud(id));
            }
        } else {
            style::wrap(ui, hint, 11., style::white(0xA0));
        }
        ui.add_space(8.);
        for (pick, session, laps) in rows {
            let when = session.started_at.to_seconds_text().replace('T', " ");
            let name = track_name::format(&session.track, &session.track_variation, &session.game);
            let icon = if matches!(pick, Pick::Cloud(_)) {
                "☁ "
            } else {
                ""
            };
            let frame = egui::Frame::new()
                .fill(style::white(0x10))
                .corner_radius(6)
                .inner_margin(egui::Margin::symmetric(12, 8))
                .show(ui, |ui| {
                    ui.set_min_width(ui.available_width());
                    ui.horizontal_wrapped(|ui| {
                        ui.spacing_mut().item_spacing.x = 12.;
                        ui.label(
                            style::text(format!("{icon}{name}"), 11., egui::Color32::WHITE)
                                .strong(),
                        );
                        ui.label(style::text(&session.car, 11., style::white(0xC0)));
                        ui.label(style::text(&session.session_type, 10., TEAL));
                        ui.label(style::text(
                            format!("{laps} {}", L::get("x.laps_2")),
                            10.,
                            TEAL,
                        ));
                        ui.label(style::text(
                            when.get(..16).unwrap_or(&when),
                            10.,
                            style::white(0xA0),
                        ));
                    });
                });
            let button = ui
                .interact(
                    frame.response.rect,
                    ui.id().with(("fred-row", pick)),
                    egui::Sense::click(),
                )
                .on_hover_cursor(egui::CursorIcon::PointingHand);
            if button.hovered() {
                ui.painter()
                    .rect_filled(button.rect, 6., style::white(0x10));
            }
            if button.clicked() {
                clicked = Some(pick);
            }
        }
        if let Some(pick) = clicked {
            self.open_fred(pick);
            ui.ctx().request_repaint();
        }
        false
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use pitcrew_services::storage::DateTime;

    #[test]
    fn reports_include_other_cars_and_cloud_rows_on_the_same_layout_newest_first() {
        let row = |id, layout: &str, car: &str| SessionInfo {
            id,
            game: "AMS2".into(),
            track: "Spa".into(),
            track_variation: layout.into(),
            car: car.into(),
            started_at: DateTime::utc(id as i64),
            ..Default::default()
        };
        let local = [
            row(3, "GP", "GT"),
            row(5, "GP", "F3"),
            row(7, "Classic", "GT"),
        ];
        let cloud = [CloudRow {
            session: row(3, "GP", "GT4"),
            laps: 17,
        }];
        let track = TrackItem::of(&local[0]);
        let rows = recent(&local, &HashMap::new(), &cloud, Some(&track));
        assert_eq!(
            rows.iter().map(|r| r.0).collect::<Vec<_>>(),
            [Pick::Local(5), Pick::Local(3), Pick::Cloud(3)]
        );
        assert_eq!(rows[2].2, 17);
        let earlier = TrackItem {
            variation: "Old".into(),
            ..track
        };
        assert_eq!(
            recent(&local, &HashMap::new(), &cloud, Some(&earlier)).len(),
            4
        );
        let many: Vec<_> = (1..=31).map(|id| row(id, "", "")).collect();
        let rows = recent(&many, &HashMap::new(), &[], None);
        assert_eq!(rows.len(), 20);
        assert_eq!(rows[19].0, Pick::Local(12));
    }
}
