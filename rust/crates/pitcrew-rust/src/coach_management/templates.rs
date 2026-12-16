//! Search the selected language and group the matching moments as in the WPF editor.
//! Snapshot the active text set once, not on every HUD frame.
use super::*;
use pitcrew_services::phrases::coach_trigger_groups as groups;

pub(super) fn readable(id: &str) -> String {
    let name = ["cc_", "ce_", "rc_", "aw_", "ch_"]
        .iter()
        .find_map(|p| id.strip_prefix(p))
        .unwrap_or(id);
    let name = ["_ed", "_jack"]
        .iter()
        .find_map(|p| name.strip_suffix(p))
        .unwrap_or(name)
        .replace('_', " ");
    let mut chars = name.chars();
    match chars.next() {
        Some(first) => format!("{}{}", first.to_uppercase(), chars.as_str()),
        None => id.into(),
    }
}

struct Moment {
    id: String,
    title: String,
    keywords: String,
    count: usize,
    own: bool,
}
struct Section {
    key: &'static str,
    label: String,
    moments: Vec<Moment>,
}
pub(super) struct Catalogue {
    language: String,
    sections: Vec<Section>,
}

impl Catalogue {
    fn new(r: &ResponseManager, coach: &str, lang: &str) -> Self {
        let mut sections: Vec<_> = groups::order(coach)
            .iter()
            .map(|&key| Section {
                key,
                label: L::get(&format!("ui.coach.group.{key}")),
                moments: vec![],
            })
            .collect();
        for id in r.get_trigger_types(coach) {
            let own = r.user_texts(lang, coach, &id);
            let changed = own.is_some();
            let lines = own.or_else(|| r.default_texts(lang, coach, &id));
            if lang != "en" && lines.is_none() {
                continue;
            }
            let lines = lines.unwrap_or_default();
            if let Some(group) = sections
                .iter_mut()
                .find(|g| g.key == groups::of(coach, &id))
            {
                let title = readable(&id);
                let keywords =
                    format!("{title}\n{id}\n{}\n{}", group.label, lines.join("\n")).to_lowercase();
                group.moments.push(Moment {
                    id,
                    title,
                    keywords,
                    count: lines.len(),
                    own: changed,
                });
            }
        }
        Self {
            language: L::lang(),
            sections,
        }
    }
    fn matches(&self, query: &str) -> Vec<(&Section, Vec<&Moment>)> {
        let query = query.trim().to_lowercase();
        self.sections
            .iter()
            .filter_map(|s| {
                let rows: Vec<_> = s
                    .moments
                    .iter()
                    .filter(|m| m.keywords.contains(&query))
                    .collect();
                (!rows.is_empty()).then_some((s, rows))
            })
            .collect()
    }
}

fn caption(section: &Section, rows: &[&Moment]) -> String {
    let count: usize = rows.iter().map(|m| m.count).sum();
    let changed = rows.iter().filter(|m| m.own).count();
    let mut line = format!(
        "{}   {}",
        section.label,
        L::get_args("ui.coach.group_count", &[rows.len().into(), count.into()])
    );
    if changed > 0 {
        line.push_str("   ");
        line.push_str(&L::get_args("ui.coach.group_own", &[changed.into()]));
    }
    line
}

impl Management {
    pub(super) fn editor(
        &mut self,
        ui: &mut egui::Ui,
        store: &LocalTelemetryStore,
        r: &ResponseManager,
        speech: Option<&Arc<Speech>>,
    ) {
        if self
            .catalogue
            .as_ref()
            .is_none_or(|c| c.language != L::lang())
        {
            self.catalogue = Some(Arc::new(Catalogue::new(r, &self.coach, &self.lang)));
        }
        style::text(ui, L::get("ui.coach.response_help"), 10., 0xb8);
        ui.add_space(4.);
        let Some(catalogue) = self.catalogue.clone() else {
            return;
        };
        let shown = catalogue.matches(&self.query);
        let Some(first) = shown.first() else {
            style::text(
                ui,
                L::get_args("ui.coach.response_no_match", &[(&self.query).into()]),
                11.,
                0xc0,
            );
            return;
        };
        let mut target = if shown
            .iter()
            .any(|(_, v)| v.iter().any(|m| m.id == self.trigger))
        {
            self.trigger.clone()
        } else {
            first.1[0].id.clone()
        };
        let search = !self.query.trim().is_empty();
        let width = (ui.available_width() * 0.40).min(430.);
        // Use separate scroll areas. Editing one moment keeps the list at the same place.
        ui.horizontal_top(|ui| {
            ui.allocate_ui_with_layout(
                egui::vec2(width, 225.),
                egui::Layout::top_down(egui::Align::Min),
                |ui| {
                    ui.set_width(width);
                    egui::ScrollArea::vertical()
                        .id_salt(("moments", &self.coach, &self.lang, &self.query))
                        .max_height(225.)
                        .show(ui, |ui| {
                            for (s, rows) in &shown {
                                egui::CollapsingHeader::new(
                                    RichText::new(caption(s, rows)).color(style::TEAL).size(11.),
                                )
                                .id_salt((&self.coach, &self.lang, s.key, search))
                                .default_open(
                                    shown.len() == 1
                                        || search
                                        || rows.iter().any(|m| m.id == target),
                                )
                                .show(ui, |ui| {
                                    for m in rows {
                                        let text =
                                            RichText::new(format!("{} ({})", m.title, m.count))
                                                .size(11.)
                                                .color(if m.own {
                                                    style::TEAL
                                                } else {
                                                    style::white(0xe0)
                                                });
                                        if ui
                                            .selectable_label(target == m.id, text)
                                            .on_hover_text(&m.id)
                                            .clicked()
                                        {
                                            target = m.id.clone();
                                        }
                                    }
                                });
                            }
                        });
                },
            );
            ui.add_space(4.);
            ui.vertical(|ui| {
                ui.set_width(ui.available_width());
                let switch = target != self.trigger;
                if switch {
                    self.flush(store, r);
                    self.trigger = target;
                    self.load_draft(r);
                    self.status.clear();
                }
                ui.push_id(self.draft_key(), |ui| self.variants(ui, store, r, speech));
            });
        });
    }

    fn variants(
        &mut self,
        ui: &mut egui::Ui,
        store: &LocalTelemetryStore,
        r: &ResponseManager,
        speech: Option<&Arc<Speech>>,
    ) {
        let (coach, lang, id) = (self.coach.clone(), self.lang.clone(), self.trigger.clone());
        let defaults = data::defaults(r, &coach, &lang, &id);
        ui.horizontal_wrapped(|ui| {
            style::text(ui, readable(&id), 12., 0xf0).on_hover_text(&id);
            let allowed = r.allowed_placeholders(&coach, &id);
            if !allowed.is_empty() {
                style::text(
                    ui,
                    L::get_args("ui.coach.response_values", &["".into()]),
                    10.,
                    0xa0,
                );
                let note = r.note(&coach, &id);
                for n in allowed {
                    let tag = format!("{{{n}}}");
                    let example = defaults
                        .iter()
                        .find(|t| t.contains(&tag))
                        .map(String::as_str)
                        .unwrap_or("-");
                    let mut tip = L::get_args(
                        "ui.coach.response_value_tip",
                        &[(&tag).into(), example.into()],
                    );
                    if !note.is_empty() {
                        tip.push_str("\n\n");
                        tip.push_str(&note);
                    }
                    style::colored(ui, tag, 11., style::TEAL).on_hover_text(tip);
                }
            }
        });
        let mut lines: Vec<String> = self.draft.split('\n').map(str::to_owned).collect();
        let mut remove = None;
        let mut changed = false;
        let mut blur = false;
        let edit_width = (ui.available_width() - 112.).max(40.);
        egui::ScrollArea::vertical()
            .id_salt("responses")
            .max_height(158.)
            .show(ui, |ui| {
                for (i, line) in lines.iter_mut().enumerate() {
                    ui.horizontal(|ui| {
                        let edit = ui.add(
                            egui::TextEdit::multiline(line)
                                .id_salt(("line", i))
                                .desired_rows(1)
                                .font(egui::FontId::proportional(11.))
                                .desired_width(edit_width),
                        );
                        changed |= edit.changed();
                        blur |= edit.lost_focus();
                        if self.focus_line == Some(i) {
                            edit.request_focus();
                            edit.scroll_to_me(None);
                            self.focus_line = None;
                        }
                        if style::grey(ui, "▶", 11., speech.is_some() && !line.trim().is_empty())
                            .on_hover_text(L::get("ui.voicelab.listen_now"))
                            .clicked()
                        {
                            self.preview(speech, store, &coach, &lang, &id, line.trim());
                        }
                        if style::grey(ui, "×", 11., !line.is_empty() || i > 0)
                            .on_hover_text(L::get("x.delete"))
                            .clicked()
                        {
                            remove = Some(i);
                        }
                    });
                }
            });
        if let Some(i) = remove {
            lines.remove(i);
            changed = true;
        }
        ui.horizontal_wrapped(|ui| {
            if style::grey(ui, L::get("ui.coach.add_response"), 10., true).clicked() {
                if lines.last().is_none_or(|line| !line.trim().is_empty()) {
                    lines.push(String::new());
                }
                self.focus_line = Some(lines.len() - 1);
                changed = true;
            }
            if style::grey(
                ui,
                L::get("ui.coach.reset_response"),
                10.,
                lines != defaults,
            )
            .clicked()
            {
                lines = defaults;
                changed = true;
            }
        });
        if changed {
            self.draft = lines.join("\n");
            self.edited = Some(Instant::now());
        }
        if blur {
            self.flush(store, r);
        }
    }
}

#[test]
fn template_sections_search_the_displayed_language_and_include_silenced_moments() {
    crate::resources::initialize_tool_language("en");
    let (_profile, s, r) = super::tests::setup();
    assert_eq!(readable("ce_brake_balance_jack"), "Brake balance");
    let list = Catalogue::new(&r, "Jack", "nl");
    let shown = list.matches("BrandsToF");
    assert_eq!(shown[0].1[0].count, 2);
    assert!(!shown[0].1[0].own);
    assert!(list.matches("rain").is_empty());
    assert!(list.matches("Pit now").is_empty());
    let by_group = list.matches(&shown[0].0.label);
    assert_eq!(by_group[0].1[0].id, "fuel");
    assert!(data::set(&s, &r, "Jack", "nl", "fuel", "").unwrap());
    let muted = Catalogue::new(&r, "Jack", "nl");
    assert!(muted.matches("Brandstof").is_empty());
    let shown = muted.matches("fuel");
    assert_eq!(shown[0].1[0].count, 0);
    assert!(shown[0].1[0].own);
}
