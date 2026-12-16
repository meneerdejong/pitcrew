use super::*;
impl VoiceLab {
    #[allow(clippy::too_many_arguments)]
    pub(super) fn community_ui(
        &mut self,
        ui: &mut egui::Ui,
        p: &Project,
        api: &Arc<PitCrewApiClient>,
        folder: &Path,
        root: &Path,
        idle: bool,
        speech: Option<&Arc<Speech>>,
    ) {
        let mine = self.page == Page::Share;
        ui.heading(t(if mine {
            "share_heading"
        } else {
            "community_heading"
        }));
        ui.label(t(if mine {
            "share_intro"
        } else {
            "community_intro"
        }));
        let logged = api.capability_auth().is_some_and(|a| {
            a.base_url == api.base_url().trim_end_matches('/') && Some(a.user) == api.user_id()
        });
        if mine {
            if !logged {
                ui.label(t("share_login"));
            }
            ui.label(t("description_label"));
            ui.add(egui::TextEdit::multiline(&mut self.description).char_limit(500));
            ui.checkbox(&mut self.consent, t("consent"));
            let mut input = Inputs::from(p, folder.into(), String::new());
            let exported =
                input.output.is_file() && input.output.with_extension("onnx.json").is_file();
            if !exported {
                ui.label(t("share_export_first"));
            }
            if ui
                .add_enabled(
                    logged
                        && idle
                        && self.consent
                        && exported
                        && std::env::var_os("PITCREW_OFFLINE").is_none(),
                    egui::Button::new(t("share_button")),
                )
                .clicked()
            {
                let connect = Remote::connect(api);
                input.text = preview_line(p, true);
                let share = Share {
                    consent: self.consent,
                    model: input.output.clone(),
                    sample: p.dir.join("sample.wav"),
                    name: p.name.clone(),
                    description: self.description.clone(),
                    language: self.lang.clone(),
                    lines: p.recorded.len(),
                    minutes: p.minutes(),
                };
                let api = api.clone();
                let account = api.capability_auth();
                self.message = t("share_sample");
                self.work(true, move || {
                    let remote = connect()?;
                    input
                        .run(&Job::new(Action::Sample))
                        .and_then(|_| {
                            // Rendering a sample may take a while. Consent belongs to the account that clicked Share.
                            if !account
                                .as_ref()
                                .zip(api.capability_auth().as_ref())
                                .is_some_and(|(before, now)| {
                                    Arc::ptr_eq(before, now)
                                        && now.base_url == api.base_url().trim_end_matches('/')
                                })
                            {
                                return Err(io::Error::other(t("share_login")));
                            }
                            remote.share(share)
                        })
                        .map_err(|e| io::Error::other(fmt("share_failed", &[e.to_string()])))?;
                    Ok(Outcome::Shared)
                });
            }
            ui.heading(t("my_voices"));
        }
        if mine && !logged {
            return;
        }
        let idle = idle && self.pending.is_none();
        if ui
            .add_enabled(idle, egui::Button::new(L::get("x.refresh")))
            .clicked()
        {
            self.board.reset();
            self.confirm = None;
            self.message.clear();
        }
        if !mine {
            self.board.languages(ui, &p.lang, idle);
        }
        if self.board.cards.is_none() {
            if idle {
                let connect = Remote::connect(api);
                let page = self.page;
                let lang = self.board.lang.clone();
                let counts = self.board.counts.clone();
                self.work(true, move || {
                    Ok(Outcome::Cards(
                        page,
                        connect().and_then(|remote| Listing::load(&remote, &lang, mine, counts)),
                    ))
                });
            }
            ui.label(t("community_loading"));
            return;
        }
        if self.board.failed {
            ui.label(t("community_offline"));
            return;
        }
        let cards = self.board.cards.clone().unwrap_or_default();
        if mine {
            if cards.is_empty() {
                ui.weak(t("my_voices_none"));
            }
        } else {
            let name = language_name(&self.board.lang);
            if cards.is_empty() {
                ui.label(format!("✦ {}", fmt("community_wanted", &[name])));
            } else {
                // The list endpoint is capped at 200, the language endpoint returns the full total.
                let count = self
                    .board
                    .counts
                    .as_ref()
                    .and_then(|m| m.get(&self.board.lang))
                    .copied()
                    .unwrap_or(cards.len() as u32);
                ui.label(fmt("community_count_in", &[count.to_string(), name]));
            }
        }
        for card in cards {
            ui.separator();
            if mine {
                ui.strong(format!("{} · {}", language_name(&card.language), card.name));
                ui.label(match card.status.as_str() {
                    "approved" => fmt("status_approved", &[card.downloads.to_string()]),
                    "rejected" => fmt(
                        "status_rejected",
                        &[card.review_note.clone().unwrap_or_default()],
                    ),
                    _ => t("status_pending"),
                });
            } else {
                ui.strong(&card.name);
                ui.weak(fmt(
                    "community_detail",
                    &[
                        card.maker.clone().unwrap_or_default(),
                        format!("{:.0}", card.minutes.unwrap_or_default()),
                        card.downloads.to_string(),
                    ],
                ));
                if let Some(text) = card.description.as_deref().filter(|s| !s.is_empty()) {
                    ui.label(text);
                }
            }
            let local = card
                .local_id()
                .and_then(|id| installed(root, &card.language, &id));
            ui.push_id(card.id, |ui| {
                ui.add_enabled_ui(idle, |ui| {
                    ui.horizontal_wrapped(|ui| {
                        if ui.button(t("play_sample")).clicked() {
                            let connect = Remote::connect(api);
                            let dir = folder.join("samples");
                            let id = card.id;
                            self.work(true, move || {
                                connect()?.sample(id, &dir).map(Outcome::Sample)
                            });
                        }
                        if !mine && local.is_none() && ui.button(t("install")).clicked() {
                            let connect = Remote::connect(api);
                            let dest = root.join("Voices");
                            let c = card.clone();
                            self.work(true, move || {
                                let tmp = tempfile::tempdir()?;
                                connect()?
                                    .install(&c, tmp.path())
                                    .and_then(|src| model::install(&src, &dest))
                                    .map_err(|e| {
                                        io::Error::other(fmt("install_failed", &[e.to_string()]))
                                    })?;
                                Ok(Outcome::Installed(c.name))
                            });
                        }
                        if mine
                            && card.is_mine
                            && ui
                                .button(t(if self.confirm == Some(card.id) {
                                    "delete_confirm"
                                } else {
                                    "delete"
                                }))
                                .clicked()
                        {
                            if self.confirm == Some(card.id) {
                                let connect = Remote::connect(api);
                                let id = card.id;
                                let name = card.name.clone();
                                self.work(true, move || {
                                    connect()?.delete(id)?;
                                    Ok(Outcome::Deleted(name))
                                });
                            } else {
                                self.confirm = Some(card.id);
                            }
                        }
                    });
                    if let Some(path) = local.as_ref().filter(|_| !mine) {
                        self.use_buttons(ui, root, &card.language, path, speech);
                    }
                })
            });
        }
    }
}

/// Browsing a language must never change the project or the language of a recording.
#[derive(Default)]
pub(super) struct Board {
    lang: String,
    counts: Option<community::Counts>,
    cards: Option<Vec<Card>>,
    failed: bool,
}
pub(super) struct Listing {
    counts: Option<community::Counts>,
    cards: Vec<Card>,
}

impl Listing {
    fn load(
        remote: &Remote,
        lang: &str,
        mine: bool,
        cached: Option<community::Counts>,
    ) -> io::Result<Self> {
        if mine {
            return Ok(Self {
                counts: None,
                cards: remote.list("", true)?,
            });
        }
        let counts = match cached {
            Some(v) => v,
            None => remote.counts()?,
        };
        let cards = if counts.get(lang).copied().unwrap_or_default() > 0 {
            remote.list(lang, false)?
        } else {
            Vec::new()
        };
        Ok(Self {
            counts: Some(counts),
            cards,
        })
    }
}
impl Board {
    pub(super) fn reset(&mut self) {
        self.counts = None;
        self.cards = None;
        self.failed = false;
    }
    pub(super) fn receive(&mut self, result: io::Result<Listing>) {
        self.failed = result.is_err();
        self.cards = Some(match result {
            Ok(list) => {
                self.counts = list.counts;
                list.cards
            }
            Err(_) => Vec::new(),
        });
    }
    fn languages(&mut self, ui: &mut egui::Ui, default: &str, idle: bool) {
        if self.lang.is_empty() {
            self.lang = default.to_string();
        }
        let Some(counts) = &self.counts else { return };
        ui.add_enabled_ui(idle, |ui| {
            ui.horizontal_wrapped(|ui| {
                for (code, _, _) in dataset::LANGS {
                    let name = language_name(code);
                    let n = counts.get(code).copied().unwrap_or_default();
                    let (label, hint) = if n > 0 {
                        (
                            format!("{name}  {n}"),
                            fmt("community_count", &[n.to_string()]),
                        )
                    } else {
                        (format!("{name}  ✦"), t("community_wanted_tip"))
                    };
                    if ui
                        .selectable_label(self.lang == code, label)
                        .on_hover_text(hint)
                        .clicked()
                        && self.lang != code
                    {
                        self.lang = code.to_owned();
                        self.cards = None;
                        self.failed = false;
                    }
                }
            })
        });
    }
}

fn language_name(lang: &str) -> String {
    crate::resources::LANGUAGES
        .iter()
        .find(|l| l.0 == lang)
        .map_or(lang, |l| l.1)
        .into()
}

pub(super) fn installed(root: &Path, lang: &str, id: &str) -> Option<PathBuf> {
    let (_, _, locale) = dataset::LANGS.iter().find(|l| l.0 == lang)?;
    if !id.starts_with(&format!("{locale}-"))
        || !id
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'_' | b'-'))
    {
        return None;
    }
    let file = root.join("Voices").join(format!("{id}.onnx"));
    (file.is_file() && file.with_extension("tokens.txt").is_file()).then_some(file)
}

impl VoiceLab {
    pub(super) fn use_buttons(
        &mut self,
        ui: &mut egui::Ui,
        root: &Path,
        lang: &str,
        path: &Path,
        speech: Option<&Arc<Speech>>,
    ) {
        ui.horizontal_wrapped(|ui| {
            for (i, coach) in ["Jack", "Carlo", "Fred"].into_iter().enumerate() {
                if ui.button(fmt("use_for_coach", &[coach.into()])).clicked() {
                    let profile = self.picker.profile(root);
                    match model::assign(&profile, lang, i, Some(path)) {
                        Ok(()) => {
                            if L::lang() == lang {
                                if let Some(s) = speech {
                                    model::apply(s, root, &profile, lang);
                                }
                            }
                            self.message = fmt("used_for", &[coach.into()]);
                        }
                        Err(e) => self.message = e.to_string(),
                    }
                }
            }
        });
    }
}

/// Public previews use a full Fred line, not the current recording prompt (possibly just a number).
pub(super) fn preview_line(p: &Project, public: bool) -> String {
    let lines = p
        .lines
        .iter()
        .filter(|l| l.part == 'B' && (!public || l.coach == "Fred"))
        .collect::<Vec<_>>();
    let n = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .subsec_nanos() as usize;
    lines
        .get(n % lines.len().max(1))
        .copied()
        .unwrap_or_else(|| &p.lines[0])
        .text
        .clone()
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn empty_board_is_distinct_from_unavailable_and_refresh_keeps_browse_language() {
        let mut board = Board {
            lang: "de".into(),
            ..Board::default()
        };
        board.receive(Err(io::Error::other("offline")));
        assert!(board.failed);
        assert!(board.cards.is_some());
        board.reset();
        assert_eq!(board.lang, "de");
        assert!(board.cards.is_none());
        board.receive(Ok(Listing {
            counts: Some(community::Counts::default()),
            cards: vec![],
        }));
        assert!(!board.failed);
        assert!(board.cards.unwrap().is_empty());
    }
    #[test]
    fn assignment_requires_matching_installed_model_and_tokens() {
        let d = tempfile::tempdir().unwrap();
        let root = d.path();
        let id = "nl_NL-community_27-medium";
        let folder = root.join("Voices");
        std::fs::create_dir(&folder).unwrap();
        let file = folder.join(format!("{id}.onnx"));
        std::fs::write(&file, b"fixture").unwrap();
        assert_eq!(installed(root, "nl", id), None);
        std::fs::write(file.with_extension("tokens.txt"), b"a 1").unwrap();
        assert_eq!(installed(root, "en", id), None);
        assert_eq!(installed(root, "nl", "nl_NL-../test"), None);
        assert_eq!(installed(root, "nl", id).as_ref(), Some(&file));
        model::assign(root, "nl", 2, Some(&file)).unwrap();
        assert_eq!(model::choices(root, "nl"), [None, None, Some(file)]);
        assert_eq!(model::choices(root, "en"), [None, None, None]);
    }
    #[test]
    fn public_sample_is_a_full_fred_line_without_changing_project() {
        let dir = tempfile::tempdir().unwrap();
        let p = Project::open(dir.path().into(), "nl", "Demo".into()).unwrap();
        let sample = preview_line(&p, true);
        assert!(p
            .lines
            .iter()
            .any(|l| l.text == sample && l.coach == "Fred" && l.part == 'B'));
    }
}
