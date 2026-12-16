use super::*;
use crate::sessions::style::lap_time;
use eframe::egui;
use pitcrew_services::phrases::L;

use super::picker_data::{self as data, ResultPage};
use pitcrew_services::api::SetupCapabilityAuth;

#[derive(Default)]
pub struct Picker {
    viewer: Option<std::sync::Weak<SetupCapabilityAuth>>,
    pending: Option<(&'static str, mpsc::Receiver<Option<ResultPage>>)>,
    drivers: Option<Vec<(i32, String)>>,
    profile: Option<data::Profile>,
    report: Option<data::Report>,
    query: String,
    error: Option<String>,
    estimate: bool,
}
impl Picker {
    fn fetch(
        &mut self,
        label: &'static str,
        load: impl FnOnce() -> Option<ResultPage> + Send + 'static,
    ) {
        let (send, receive) = mpsc::sync_channel(1);
        self.pending = Some((label, receive));
        self.error = None;
        thread::spawn(move || {
            let _ = send.send(load());
        });
    }
    fn poll(&mut self, store: &LocalTelemetryStore, link: &Link) {
        let Some((_, rx)) = &self.pending else {
            return;
        };
        let result = rx.try_recv();
        if matches!(result, Err(mpsc::TryRecvError::Empty)) {
            return;
        }
        self.pending = None;
        match result.ok().flatten() {
            Some(ResultPage::Drivers(rows)) => {
                self.drivers = Some(rows);
                self.profile = None;
                self.report = None;
            }
            Some(ResultPage::Profile(profile)) => self.profile = Some(profile),
            Some(ResultPage::Report(report)) => self.report = Some(report),
            Some(ResultPage::Selected(r, trace)) if r.best > 0. => {
                self.save(store, link, Some(r), trace);
                if self.error.is_some() {
                    return;
                }
                self.drivers = None;
                self.profile = None;
                self.report = None;
            }
            Some(ResultPage::Selected(r, _)) => {
                self.error = Some(L::get_args("ui.delta.no_lap_time", &[r.name.into()]))
            }
            None => self.error = Some(L::get("ui.sync.download_failed")),
        }
    }
    pub fn ui(
        &mut self,
        ui: &mut egui::Ui,
        store: &LocalTelemetryStore,
        link: &Link,
        api: &Arc<PitCrewApiClient>,
        current_track: &str,
    ) {
        let viewer = api.capability_auth().filter(|v| {
            std::env::var_os("PITCREW_OFFLINE").is_none()
                && v.base_url == api.base_url().trim_end_matches('/')
        });
        let same = match (self.viewer.as_ref(), viewer.as_ref()) {
            (Some(old), Some(now)) => old.ptr_eq(&Arc::downgrade(now)),
            (None, None) => true,
            _ => false,
        };
        if !same {
            *self = Self {
                viewer: viewer.as_ref().map(Arc::downgrade),
                ..Default::default()
            };
        }
        let mut choice = link
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
            .clone();
        // The C# DeltaModeCombo under its teal header, in the C# order (the saved value is the DeltaMode number).
        crate::account::look::sub(ui, 8., L::get("x.lap_delta_mode"));
        let old = choice.mode;
        egui::ComboBox::from_id_salt("driver-delta-mode")
            .width(ui.available_width())
            .selected_text(L::get(mode_key(choice.mode)))
            .show_ui(ui, |ui| {
                for mode in [
                    DeltaMode::SessionBest,
                    DeltaMode::OtherPlayer,
                    DeltaMode::PersonalBest,
                    DeltaMode::LastLap,
                    DeltaMode::Optimal,
                ] {
                    ui.selectable_value(&mut choice.mode, mode, L::get(mode_key(mode)));
                }
            })
            .response
            .on_hover_text(L::get("ui.delta.mode_tooltip"));
        if old != choice.mode {
            match store.save_coach_setting("ui_delta_mode", &(choice.mode as i32).to_string()) {
                Ok(()) => {
                    link.lock()
                        .unwrap_or_else(std::sync::PoisonError::into_inner)
                        .mode = choice.mode
                }
                Err(e) => self.error = Some(e.to_string()),
            }
        }
        if choice.mode != DeltaMode::OtherPlayer {
            self.pending = None;
            self.drivers = None;
            self.profile = None;
            self.report = None;
            return;
        }
        self.poll(store, link);
        let selected = link
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
            .clone();
        if let Some(r) = &selected.rival {
            ui.horizontal_wrapped(|ui| {
                ui.label(L::get_args(
                    "ui.delta.reference_set",
                    &[
                        r.name.clone().into(),
                        lap_time(r.best).into(),
                        r.track.clone().into(),
                        r.car.clone().into(),
                    ],
                ));
                if ui.button(L::get("x.clear")).clicked() {
                    self.pending = None;
                    self.save(store, link, None, None);
                    self.drivers = None;
                    self.profile = None;
                    self.report = None;
                }
            });
            if !current_track.is_empty()
                && !r.track.is_empty()
                && !r.track.eq_ignore_ascii_case(current_track)
            {
                ui.label(L::get_args(
                    "ui.delta.other_track",
                    &[r.track.clone().into()],
                ));
            } else if let Some(trace) = &selected.preview {
                ui.label(L::get_args(
                    "ui.delta.reference_loaded",
                    &[trace.count().into()],
                ));
            } else if self.estimate {
                ui.label(L::get("ui.delta.telemetry_unavailable"));
            }
        }
        if let Some(err) = &self.error {
            ui.label(err);
        }
        if let Some((label, _)) = &self.pending {
            let label = *label;
            ui.horizontal_wrapped(|ui| {
                ui.spinner();
                ui.label(L::get(label));
                if ui.button(L::get("x.cancel")).clicked() {
                    self.pending = None;
                }
            });
            ui.ctx()
                .request_repaint_after(std::time::Duration::from_millis(100));
            return;
        }
        let Some(viewer) = viewer else {
            ui.label(L::get("ui.delta.login_first"));
            return;
        };
        if self.drivers.is_none() {
            if ui.button(L::get("ui.delta.select_player")).clicked() {
                let api = api.clone();
                let name = api.username().unwrap_or_default();
                self.query.clear();
                self.fetch("ui.delta.loading_players", move || {
                    let json = api.community_profiles_as(&viewer)?;
                    Some(ResultPage::Drivers(data::drivers(&json, viewer.user, name)))
                });
            }
            return;
        }
        if self.report.is_some() {
            if ui.button(L::get("ui.fred.back_to_profile")).clicked() {
                self.report = None;
                self.error = None;
            }
        } else if self.profile.is_some() {
            if ui.button(L::get("ui.delta.back_to_players")).clicked() {
                self.profile = None;
                self.report = None;
                self.error = None;
            }
        } else {
            ui.add(
                egui::TextEdit::singleline(&mut self.query)
                    .hint_text(L::get("ui.social.search"))
                    .desired_width(ui.available_width()),
            );
        }
        let mut driver = None;
        let mut selection = None;
        let mut open_report = None;
        egui::ScrollArea::vertical()
            .id_salt("delta-rivals")
            .max_height(if self.profile.is_some() { 260. } else { 155. })
            .show(ui, |ui| {
                if let Some(report) = &self.report {
                    let r = &report.rival;
                    ui.strong(format!("{} · {} · {}", r.name, r.track, r.car));
                    ui.horizontal_wrapped(|ui| {
                        ui.strong(lap_time(r.best));
                        if ui.button(L::get("ui.delta.select_player")).clicked() {
                            selection = Some(r.clone());
                        }
                    });
                    if report.advice.is_empty() || report.advice == "—" {
                        ui.weak(L::get("coach.report.no_data"));
                    } else {
                        crate::broadcast::dialogue(ui, &report.advice, true);
                    }
                } else if let Some(profile) = &self.profile {
                    ui.strong(&profile.name);
                    if let Some(stats) = &profile.stats {
                        ui.label(L::get_args(
                            "ui.delta.player_line",
                            &[
                                stats.level.clone().into(),
                                stats.rating.clone().into(),
                                stats.completed.into(),
                            ],
                        ));
                        ui.horizontal_wrapped(|ui| {
                            for (label, value) in [
                                ("ui.fred.stat_class", stats.class.clone()),
                                ("ui.fred.stat_total_xp", stats.xp.to_string()),
                                ("ui.fred.stat_laps", stats.laps.to_string()),
                            ] {
                                if !value.is_empty() {
                                    ui.weak(format!("{}  {}", L::get(label), value));
                                }
                            }
                        });
                    }
                    ui.separator();
                    if profile.hidden {
                        ui.weak(L::get("ui.profile.hidden"));
                    } else if profile.sessions.is_empty() {
                        ui.label(L::get("ui.delta.no_sessions_found"));
                    }
                    for (r, laps) in &profile.sessions {
                        let laps = L::get_args("ui.delta.laps_count", &[(*laps).into()]);
                        // WPF's direct choice and Avalonia's optional Fred/Ed report before choosing.
                        ui.push_id(r.session, |ui| {
                            ui.horizontal_wrapped(|ui| {
                                if ui
                                    .selectable_label(
                                        false,
                                        format!(
                                            "{} · {} · {} · {}",
                                            r.track,
                                            r.car,
                                            laps,
                                            lap_time(r.best)
                                        ),
                                    )
                                    .clicked()
                                {
                                    selection = Some(r.clone());
                                }
                                if ui
                                    .link(L::get("x.reports"))
                                    .on_hover_text(L::get("x.fred_ed_race_report"))
                                    .clicked()
                                {
                                    open_report = Some(r.clone());
                                }
                            })
                        });
                    }
                } else if let Some(drivers) = &self.drivers {
                    let query = self.query.trim().to_lowercase();
                    let mut found = false;
                    for (id, name) in drivers {
                        let own = *id == viewer.user;
                        if !query.is_empty()
                            && !name.to_lowercase().contains(&query)
                            && !(own
                                && L::get("ui.delta.my_sessions")
                                    .to_lowercase()
                                    .contains(&query))
                        {
                            continue;
                        }
                        found = true;
                        let label = if own {
                            format!("{name}  ·  {}", L::get("ui.delta.my_sessions_label"))
                        } else {
                            name.clone()
                        };
                        if ui.selectable_label(false, label).clicked() {
                            driver = Some((*id, name.clone()));
                        }
                    }
                    if !found {
                        ui.label(L::get("ui.delta.no_players_found"));
                    }
                }
            });
        if ui.button(L::get("x.cancel")).clicked() {
            self.drivers = None;
            self.profile = None;
            self.report = None;
            self.error = None;
        }
        let api = api.clone();
        if let Some(r) = selection {
            let from_report = self.report.is_some();
            self.fetch("ui.delta.downloading_reference", move || {
                data::select(&api, &viewer, r, from_report)
            });
        } else if let Some(r) = open_report {
            self.fetch("ui.local.report_making", move || {
                data::report(&api, &viewer, r)
            });
        } else if let Some((id, name)) = driver {
            self.fetch("ui.delta.loading_sessions", move || {
                data::profile(&api, &viewer, id, &name)
            });
        }
    }
    fn save(
        &mut self,
        store: &LocalTelemetryStore,
        link: &Link,
        rival: Option<Rival>,
        preview: Option<Arc<LapTrace>>,
    ) {
        let blank = Rival {
            name: String::new(),
            user: 0,
            session: 0,
            track: String::new(),
            car: String::new(),
            best: 0.,
        };
        let r = rival.as_ref().unwrap_or(&blank);
        let id = r.user.to_string();
        let session = r.session.to_string();
        let time = format!("{:.4}", r.best);
        match store.save_coach_settings_atomically(
            &[
                ("ui_delta_player_name", &r.name),
                ("ui_delta_player_user_id", &id),
                ("ui_delta_player_session_id", &session),
                ("ui_delta_player_track", &r.track),
                ("ui_delta_player_car", &r.car),
                ("ui_delta_player_best_lap", &time),
            ],
            true,
        ) {
            Ok(()) => {
                let mut saved = link
                    .lock()
                    .unwrap_or_else(std::sync::PoisonError::into_inner);
                self.estimate = rival.is_some() && preview.is_none();
                saved.rival = rival;
                saved.preview = preview;
                self.error = None;
            }
            Err(e) => self.error = Some(e.to_string()),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn confirmation_and_clear_persist_and_invalid_selection_keeps_previous_lap() {
        let dir = tempfile::tempdir().unwrap();
        let db = LocalTelemetryStore::new();
        assert!(db.initialize(dir.path().to_str()));
        let mut picker = Picker::default();
        let shared = link(&db);
        let rival = Rival {
            user: 5,
            name: "Rival".into(),
            session: 77,
            track: "Spa".into(),
            car: "GT3".into(),
            best: 120.25,
        };
        let apply = |picker: &mut Picker, r: Rival| {
            let (send, receive) = mpsc::sync_channel(1);
            picker.pending = Some(("ui.delta.downloading_reference", receive));
            send.send(Some(ResultPage::Selected(r, None))).unwrap();
            picker.poll(&db, &shared);
        };
        apply(&mut picker, rival.clone());
        assert!(picker.estimate && picker.error.is_none());
        assert_eq!(lap_time(rival.best), "2:00.250");
        assert_eq!(link(&db).lock().unwrap().rival.as_ref(), Some(&rival));
        apply(
            &mut picker,
            Rival {
                best: 0.,
                ..rival.clone()
            },
        );
        assert!(picker.error.is_some());
        assert_eq!(shared.lock().unwrap().rival.as_ref(), Some(&rival));
        picker.save(&db, &shared, None, None);
        assert!(picker.error.is_none() && !picker.estimate);
        assert!(link(&db).lock().unwrap().rival.is_none());
    }
}
