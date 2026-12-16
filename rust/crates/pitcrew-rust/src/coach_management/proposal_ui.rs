use super::*;
use pitcrew_services::analysis::NightProposal;

impl Management {
    pub(super) fn proposals_label(&self) -> String {
        let open: usize = self
            .nights
            .iter()
            .flat_map(|(_, sets)| sets)
            .map(|set| night::open(set, &self.choices))
            .sum();
        if open == 0 {
            L::get("x.night_proposals")
        } else {
            L::get_args("x.night_proposals_count", &[(open as i32).into()])
        }
    }

    pub(super) fn reload_nights(&mut self, store: &LocalTelemetryStore) {
        self.nights = Some(night::read(&self.profile));
        match data::decisions(store) {
            Ok(data) => self.choices = data,
            Err(e) => {
                if self.page == Page::Night {
                    self.status = e;
                }
                return;
            }
        }
        if self.page == Page::Night && Self::export_pending(store) {
            self.status = L::get("ui.coach.night_export_failed");
        }
    }

    fn export_pending(store: &LocalTelemetryStore) -> bool {
        store
            .get_coach_setting(data::DIRTY)
            .ok()
            .flatten()
            .as_deref()
            == Some("1")
    }
    pub(super) fn proposals(
        &mut self,
        ui: &mut egui::Ui,
        store: &LocalTelemetryStore,
        r: &ResponseManager,
        speech: Option<&Arc<Speech>>,
    ) {
        if self.nights.is_none() {
            self.reload_nights(store);
        }
        ui.horizontal_wrapped(|ui| {
            if ui.button(L::get("x.refresh_2")).clicked() {
                self.reload_nights(store);
                ui.ctx().request_repaint();
            }
            if (!self.choices.is_empty() || Self::export_pending(store))
                && ui.button(L::get("ui.coach.night_export_retry")).clicked()
            {
                self.status = L::get(if night::export(&self.profile, store).is_ok() {
                    "ui.coach.night_export_ok"
                } else {
                    "ui.coach.night_export_failed"
                });
            }
        });
        let id = night::id(store);
        if !id.is_empty() {
            ui.label(format!("{} {}", L::get("ui.coach.night_profile_id"), id));
        }
        let mut action = None;
        let mut preview = None;
        let (source, sets) = self.nights.as_ref().unwrap();
        if sets.is_empty() {
            ui.label(L::get_args(
                "ui.coach.proposals_none",
                &[source.display().to_string().into()],
            ));
        }
        for (i, set) in sets.iter().enumerate() {
            ui.add_space(if i == 0 { 4. } else { 16. });
            ui.label(
                RichText::new(night::heading(set))
                    .size(12.)
                    .strong()
                    .color(style::RED),
            );
            let mut body = |ui: &mut egui::Ui| {
                if !set.debrief.is_empty() {
                    ui.label(&set.debrief);
                }
                if !set.points.is_empty() {
                    ui.strong(L::get("ui.coach.proposals_points"));
                }
                for p in &set.points {
                    ui.label(
                        [&p.game, &p.track, &p.car]
                            .into_iter()
                            .filter(|x| !x.is_empty())
                            .map(String::as_str)
                            .collect::<Vec<_>>()
                            .join(" · "),
                    );
                    ui.label(&p.point);
                    if !p.why.is_empty() {
                        ui.weak(&p.why);
                    }
                }
                if !set.texts.is_empty() {
                    ui.strong(L::get("ui.coach.proposals_texts"));
                }
                for p in &set.texts {
                    let decision = self.choices.get(&p.id);
                    egui::Frame::new()
                        .fill(style::white(if decision.is_some() { 0x0C } else { 0x18 }))
                        .corner_radius(3)
                        .inner_margin(egui::Margin::symmetric(8, 6))
                        .show(ui, |ui| {
                            ui.set_width(ui.available_width());
                            ui.label(
                                RichText::new(format!(
                                    "{} · {} ({})",
                                    p.coach,
                                    templates::readable(&p.trigger),
                                    p.lang.to_uppercase()
                                ))
                                .size(11.)
                                .strong(),
                            )
                            .on_hover_text(&p.trigger);
                            egui::Grid::new(("proposal-text", &p.id))
                                .num_columns(2)
                                .spacing([8., 2.])
                                .max_col_width((ui.available_width() - 84.).max(60.))
                                .show(ui, |ui| {
                                    for (key, value, alpha) in [
                                        ("ui.coach.proposal_now", &p.current, 0xA0),
                                        ("ui.coach.proposal_new", &p.proposed, 0xFF),
                                        ("ui.coach.proposal_why", &p.why, 0xA0),
                                    ] {
                                        if value.trim().is_empty() {
                                            continue;
                                        }
                                        style::text(ui, L::get(key), 10., 0xA0);
                                        style::text(ui, value, 11., alpha);
                                        ui.end_row();
                                    }
                                });
                            ui.horizontal_wrapped(|ui| {
                                let state = decision.map_or("", |d| d.status.as_str());
                                if let Some(key) = match state {
                                    "left" => Some("ui.coach.proposal_left"),
                                    "taken" => Some("ui.coach.proposal_taken"),
                                    "gone" => Some("ui.coach.proposal_gone"),
                                    "refused" => Some("ui.coach.proposal_refused"),
                                    _ => None,
                                } {
                                    let label = if let Some(taken) =
                                        decision.filter(|d| d.status == "taken")
                                    {
                                        let time = crate::community::style::date_time(&taken.when);
                                        L::get_args(key, &[time.into()])
                                    } else {
                                        L::get(key)
                                    };
                                    let colour = match state {
                                        "taken" => style::TEAL,
                                        "left" => style::white(0xA0),
                                        _ => Color32::from_rgb(0xFF, 0xC7, 0x73),
                                    };
                                    style::colored(ui, label, 10., colour);
                                }
                                if ui
                                    .add_enabled(
                                        speech.is_some(),
                                        egui::Button::new(L::get("ui.voicelab.listen_now")),
                                    )
                                    .clicked()
                                {
                                    preview = Some(p.clone());
                                }
                                let mut button = |key, kind| {
                                    if ui.button(L::get(key)).clicked() {
                                        action = Some((p.clone(), kind));
                                    }
                                };
                                match state {
                                    "taken" => button("ui.coach.proposal_undo", data::Action::Undo),
                                    "left" => button("ui.coach.proposal_take", data::Action::Take),
                                    "gone" | "refused" => (),
                                    _ => {
                                        button("ui.coach.proposal_take", data::Action::Take);
                                        button("ui.coach.proposal_leave", data::Action::Leave);
                                    }
                                }
                            });
                        });
                }
                if !set.observations.is_empty() {
                    ui.strong(L::get("ui.coach.proposals_observations"));
                    for o in &set.observations {
                        ui.label(o);
                    }
                }
            };
            // The latest debrief stays visible. Use a stable id so updating the count keeps older nights open.
            if i == 0 {
                body(ui);
            } else {
                egui::CollapsingHeader::new(
                    RichText::new(night::fold(set, &self.choices))
                        .size(11.)
                        .color(style::TEAL),
                )
                .id_salt(("night", &self.profile, &set.date))
                .default_open(false)
                .show(ui, body);
            }
        }
        if let Some(p) = preview {
            self.preview(speech, store, &p.coach, &p.lang, &p.trigger, &p.proposed);
        }
        if let Some((p, a)) = action {
            self.apply_proposal(store, r, &p, a);
            ui.ctx().request_repaint();
        }
    }
    pub(super) fn apply_proposal(
        &mut self,
        store: &LocalTelemetryStore,
        r: &ResponseManager,
        p: &NightProposal,
        a: data::Action,
    ) {
        self.flush(store, r);
        if self
            .drafts
            .contains_key(&format!("{}/{}/{}", p.coach, p.lang, p.trigger))
        {
            self.status = L::get_args("ui.coach.responses_refused", &[(&p.trigger).into()]);
            return;
        }
        match data::decide(store, r, p, a) {
            Ok(state) => {
                match data::decisions(store) {
                    Ok(choices) => self.choices = choices,
                    Err(e) => {
                        self.status = e;
                        return;
                    }
                }
                self.catalogue = None;
                if self.trigger == p.trigger && self.coach == p.coach && self.lang == p.lang {
                    self.select(r);
                }
                self.status = if night::export(&self.profile, store).is_err() {
                    L::get("ui.coach.night_export_failed")
                } else {
                    L::get(match state.as_str() {
                        "gone" => "ui.coach.proposal_gone",
                        "refused" => "ui.coach.proposal_refused",
                        _ => "ui.coach.saved_local",
                    })
                };
            }
            Err(e) => self.status = e,
        }
    }
}
