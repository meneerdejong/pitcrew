//! Community > Players and teams (MainWindow.xaml "SUB-TAB: FRIENDS AND TEAMS", MainWindow.Social.cs): the lead and the
//! status on top; on the left finding a player, the requests, the friends and the privacy switches; on the right the
//! team requests, your teams, making a team and finding one.
use super::style::{self, white, RED, TEAL};
use super::{change, open_chat, player, Api, Chat, Community, Reply, Request, PRIVACY};
use eframe::egui::{self, Color32};
use pitcrew_services::api::social::SocialTeam;
use pitcrew_services::phrases::L;

/// SocialHeading: 10, bold, red, Margin 0,10,0,4.
fn heading(ui: &mut egui::Ui, text: String) {
    ui.add_space(10.);
    style::bold(ui, text, 10., RED);
    ui.add_space(4.);
}
/// SocialNote: 10, #80FFFFFF.
fn note(ui: &mut egui::Ui, text: String) {
    style::label(ui, text, 10., white(0x80));
}
/// The label above a box: 10, #80FFFFFF.
fn caption(ui: &mut egui::Ui, text: String) {
    style::label(ui, text, 10., white(0x80));
}
/// SocialRow: the text on the left, the buttons on the right.
fn row(ui: &mut egui::Ui, text: String, buttons: impl FnOnce(&mut egui::Ui)) {
    ui.horizontal(|ui| {
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            ui.spacing_mut().item_spacing.x = 4.;
            buttons(ui);
            ui.with_layout(egui::Layout::left_to_right(egui::Align::Center), |ui| {
                ui.add(egui::Label::new(style::text(text, 11., Color32::WHITE)).truncate().selectable(false));
            });
        });
    });
}
/// A search box with its button docked on the right; true when it was asked.
fn search(ui: &mut egui::Ui, value: &mut String, limit: usize) -> bool {
    let mut asked = false;
    ui.horizontal(|ui| {
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            asked = style::small(ui, L::get("ui.social.search"), false).clicked();
            ui.add_space(4.);
            ui.with_layout(egui::Layout::left_to_right(egui::Align::Center), |ui| {
                let edit = egui::TextEdit::singleline(value).char_limit(limit).desired_width(ui.available_width() - 16.);
                let field = style::field(ui, edit, white(0x15));
                asked |= field.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter));
            });
        });
    });
    asked
}

impl Community {
    pub(super) fn social_page(&mut self, ui: &mut egui::Ui, api: &Api, action: &mut Option<Request>) {
        style::label(ui, L::get("ui.social.lead"), 11., white(0x80));
        if !self.status.is_empty() {
            ui.add_space(4.);
            style::label(ui, self.status.clone(), 10., TEAL);
        }
        ui.add_space(6.);
        let user = api.user_id().unwrap_or_default();
        let height = style::page_height(ui, 200.);
        let half = ((ui.available_width() - 10.) / 2.).max(160.);
        ui.horizontal_top(|ui| {
            ui.spacing_mut().item_spacing.x = 10.;
            ui.allocate_ui(egui::vec2(half, height), |ui| {
                egui::ScrollArea::vertical().id_salt("social-left").auto_shrink([false, false]).show(ui, |ui| {
                    ui.set_width(half - 12.);
                    if self.request.is_some() { ui.disable(); }
                    self.players_column(ui, api, user, action);
                });
            });
            ui.allocate_ui(egui::vec2(half, height), |ui| {
                egui::ScrollArea::vertical().id_salt("social-right").auto_shrink([false, false]).show(ui, |ui| {
                    ui.set_width(half - 12.);
                    if self.request.is_some() { ui.disable(); }
                    self.teams_column(ui, api, user, action);
                });
            });
        });
    }

    fn players_column(&mut self, ui: &mut egui::Ui, api: &Api, user: i32, action: &mut Option<Request>) {
        caption(ui, L::get("ui.social.find_player"));
        ui.add_space(2.);
        if search(ui, &mut self.person_query, 100) {
            let q = self.person_query.trim().to_owned();
            if q.chars().count() >= 2 {
                *action = Some(Box::new(move |s, _| s.find_players(&q).map(Reply::Players)));
            } else {
                self.people = None;
            }
        }
        ui.add_space(4.);
        let (friends, requests) = self.lists.as_ref()
            .map(|l| (l.friends.as_deref(), l.requests.as_ref())).unwrap_or_default();
        // SocialFoundPlayersPanel
        if let Some(found) = self.people.clone() {
            if found.is_empty() {
                note(ui, L::get("ui.social.no_results"));
            }
            for p in &found {
                let id = p.id;
                row(ui, p.name.clone(), |ui| {
                    // right to left: the relation, then Open
                    let incoming = requests.into_iter().flat_map(|r| &r.incoming).find(|r| r.user_id == id).map(|r| r.id);
                    if friends.unwrap_or_default().iter().any(|f| f.id == id) {
                        style::small_off(ui, L::get("ui.social.is_friend"));
                    } else if let Some(request) = incoming {
                        if style::small(ui, L::get("ui.social.accept"), true).clicked() {
                            *action = Some(Box::new(move |s, _| {
                                Some(Reply::Changed(L::get(if s.accept_friend(request) { "ui.social.now_friends" } else { "ui.social.failed" })))
                            }));
                        }
                    } else if requests.into_iter().flat_map(|r| &r.outgoing).any(|r| r.user_id == id) {
                        style::small_off(ui, L::get("ui.social.sent"));
                    } else if friends.is_some() && requests.is_some() && id != user && style::small(ui, L::get("ui.social.add_friend"), true).clicked() {
                        *action = Some(player::ask_friend(id));
                    }
                    if style::small(ui, L::get("ui.profile.open"), false).clicked() {
                        *action = player::open(id, api, &self.player_lifetime);
                    }
                });
            }
        }
        // SocialFriendsPanel: the requests, then the friends
        if let Some(requests) = requests {
            if !requests.incoming.is_empty() || !requests.outgoing.is_empty() {
                heading(ui, L::get("ui.social.requests"));
            }
            for r in &requests.incoming {
                let id = r.id;
                row(ui, format!("{} · {}", r.name, L::get("ui.social.wants_friend")), |ui| {
                    if style::small(ui, L::get("ui.social.decline"), false).clicked() {
                        *action = Some(change(move |s| s.drop_friend_request(id)));
                    }
                    if style::small(ui, L::get("ui.social.accept"), true).clicked() {
                        *action = Some(Box::new(move |s, _| {
                            Some(Reply::Changed(L::get(if s.accept_friend(id) { "ui.social.now_friends" } else { "ui.social.failed" })))
                        }));
                    }
                });
            }
            for r in &requests.outgoing {
                let id = r.id;
                row(ui, L::get_args("ui.social.waiting_for", &[r.name.clone().into()]), |ui| {
                    if style::small(ui, L::get("ui.social.cancel"), false).clicked() {
                        *action = Some(change(move |s| s.drop_friend_request(id)));
                    }
                });
            }
        }
        heading(ui, L::get("ui.social.friends"));
        if friends.is_some_and(|f| f.is_empty()) {
            note(ui, L::get("ui.social.no_friends"));
        }
        for f in friends.unwrap_or_default() {
            let (id, name) = (f.id, f.name.clone());
            row(ui, format!("{} {}", if f.online { "🟢" } else { "⚪" }, f.name), |ui| {
                if style::small(ui, L::get("ui.social.remove"), false).clicked() {
                    self.confirmation = Some((
                        L::get_args("ui.social.remove_sure", &[name.clone().into()]),
                        change(move |s| s.remove_friend(id)),
                    ));
                }
                if style::small(ui, L::get("ui.social.message"), false).clicked() {
                    let name = name.clone();
                    *action = Some(Box::new(move |_, a| Chat::direct(a, id, name).map(Reply::Chat)));
                }
                if style::small(ui, L::get("ui.profile.open"), false).clicked() {
                    *action = player::open(id, api, &self.player_lifetime);
                }
            });
        }
        // Privacy: what other players see on your page
        ui.add_space(12.);
        style::bold(ui, L::get("ui.profile.privacy"), 10., RED);
        ui.add_space(4.);
        let enabled = self.privacy.is_some() && self.request.is_none();
        let mut choice = self.privacy.unwrap_or([true; 4]);
        let old = choice;
        ui.add_enabled_ui(enabled, |ui| {
            for (i, key) in PRIVACY.iter().enumerate() {
                ui.checkbox(&mut choice[i], style::text(L::get(&format!("ui.profile.show_{key}")), 11., Color32::WHITE));
            }
        });
        if enabled && old != choice {
            // Retain the acknowledged values until the server confirms the four flags together.
            *action = Some(Box::new(move |s, _| {
                let values = std::array::from_fn::<_, 4, _>(|i| (PRIVACY[i], choice[i]));
                Some(if s.set_my_privacy(&values) { Reply::Privacy(choice) } else { Reply::Error(L::get("ui.social.failed")) })
            }));
        }
    }

    fn teams_column(&mut self, ui: &mut egui::Ui, api: &Api, user: i32, action: &mut Option<Request>) {
        if let Some(mine) = self.lists.as_ref().and_then(|l| l.teams.clone()) {
            if !mine.waiting.is_empty() {
                heading(ui, L::get("ui.social.requests"));
            }
            for w in &mine.waiting {
                let id = w.id;
                let text = if w.kind == "invite" {
                    L::get_args("ui.social.invited_you", &[w.team_name.clone().into()])
                } else {
                    L::get_args("ui.social.wants_in", &[w.name.clone().into(), w.team_name.clone().into()])
                };
                row(ui, text, |ui| {
                    if style::small(ui, L::get("ui.social.decline"), false).clicked() {
                        *action = Some(change(move |s| s.drop_team_invite(id)));
                    }
                    if style::small(ui, L::get("ui.social.accept"), true).clicked() {
                        *action = Some(Box::new(move |s, _| {
                            Some(if s.accept_team(id) { Reply::Changed(String::new()) } else { Reply::Error(L::get("ui.social.failed")) })
                        }));
                    }
                });
            }
            heading(ui, L::get("ui.social.my_teams"));
            if mine.teams.is_empty() {
                note(ui, L::get("ui.social.no_teams"));
            }
            for team in &mine.teams {
                self.team_card(ui, api, user, team, action);
            }
        }

        // Making a team
        ui.add_space(10.);
        caption(ui, L::get("ui.social.team_name"));
        ui.add_space(2.);
        style::field(ui, egui::TextEdit::singleline(&mut self.team_name).char_limit(60).desired_width(f32::INFINITY), white(0x15));
        ui.add_space(4.);
        caption(ui, L::get("ui.social.team_description"));
        ui.add_space(2.);
        style::field(ui, egui::TextEdit::singleline(&mut self.team_description).char_limit(300).desired_width(f32::INFINITY), white(0x15));
        ui.add_space(4.);
        if style::button(ui, L::get("ui.social.create_team"), 10., style::alpha(RED, 0x30), (8., 4.)).clicked()
            && !self.team_name.trim().is_empty()
        {
            let name = self.team_name.trim().to_owned();
            let description = self.team_description.trim().to_owned();
            *action = Some(Box::new(move |s, _| {
                Some(match s.create_team(&name, &description).as_str() {
                    "" => Reply::TeamCreated(name, description),
                    "name_taken" => Reply::Error(L::get("ui.social.name_taken")),
                    _ => Reply::Error(L::get("ui.social.failed")),
                })
            }));
        }
        ui.add_space(10.);

        // Finding a team
        caption(ui, L::get("ui.social.find_team"));
        ui.add_space(2.);
        if search(ui, &mut self.team_query, 60) {
            let query = self.team_query.trim().to_owned();
            *action = Some(Box::new(move |s, _| s.find_teams(&query).map(Reply::Teams)));
        }
        ui.add_space(4.);
        if let Some(found) = &self.teams {
            if found.is_empty() {
                note(ui, L::get("ui.social.no_results"));
            }
            let mine = |id: i32| self.lists.as_ref().and_then(|l| l.teams.as_ref()).is_some_and(|l| l.teams.iter().any(|t| t.id == id));
            for team in found {
                let id = team.id;
                let member = mine(id);
                row(ui, L::get_args("ui.social.team_line", &[team.name.clone().into(), team.members.into(), team.owner.clone().into()]), |ui| {
                    if member {
                        style::small_off(ui, L::get("ui.social.member"));
                    } else if style::small(ui, L::get("ui.social.join"), true).clicked() {
                        *action = Some(Box::new(move |s, _| {
                            Some(match s.join_team(id) {
                                None => Reply::Error(L::get("ui.social.failed")),
                                Some(status) => Reply::Changed(L::get(if status == "member" { "ui.social.joined" } else { "ui.social.join_sent" })),
                            })
                        }));
                    }
                });
            }
        }
    }

    /// SocialTeamCard: the team on #10FFFFFF, its buttons, the owner's invite and the members when opened.
    fn team_card(&mut self, ui: &mut egui::Ui, api: &Api, user: i32, team: &SocialTeam, action: &mut Option<Request>) {
        let owner = team.owner_id == user;
        let id = team.id;
        style::card(white(0x10), 6, 8, 8).show(ui, |ui| {
            ui.set_width(ui.available_width());
            style::bold(ui, L::get_args("ui.social.team_line", &[team.name.clone().into(), team.members.into(), team.owner.clone().into()]), 11., Color32::WHITE);
            if !team.description.is_empty() {
                note(ui, team.description.clone());
            }
            ui.add_space(4.);
            ui.horizontal_wrapped(|ui| {
                ui.spacing_mut().item_spacing = egui::vec2(4., 4.);
                if style::small(ui, L::get("ui.social.team_chat"), true).clicked() && team.conversation_id > 0 {
                    *action = Some(open_chat(team.conversation_id, team.name.clone(), None));
                }
                if style::small(ui, L::get("ui.social.voice"), true).clicked() {
                    *action = Some(Box::new(move |s, _| {
                        Some(match s.team_voice(id) {
                            Some((channel, name)) => Reply::TeamVoice(channel, name),
                            None => Reply::Error(L::get("ui.social.failed")),
                        })
                    }));
                }
                if style::small(ui, L::get("ui.social.members"), false).clicked() {
                    if self.lists.as_mut().and_then(|l| l.members.remove(&id)).is_none() {
                        *action = Some(Box::new(move |s, _| s.team_members(id).map(|m| Reply::Members(id, m))));
                    }
                }
                let (key, sure) = if owner { ("ui.social.delete_team", "ui.social.delete_sure") } else { ("ui.social.leave", "ui.social.leave_sure") };
                if style::small(ui, L::get(key), false).clicked() {
                    self.confirmation = Some((
                        L::get_args(sure, &[team.name.clone().into()]),
                        Box::new(move |s, _| {
                            let ok = if owner { s.delete_team(id) } else { s.leave(id) };
                            Some(if ok { Reply::Changed(String::new()) } else { Reply::Error(L::get("ui.social.failed")) })
                        }),
                    ));
                }
            });
            // The owner invites a friend straight from the card
            let friends = self.lists.as_ref().and_then(|l| l.friends.as_deref()).unwrap_or_default();
            if owner && !friends.is_empty() {
                ui.add_space(6.);
                ui.horizontal(|ui| {
                    style::label(ui, L::get("ui.social.invite_friend"), 10., white(0x80));
                    let pick = self.invite_pick.entry(id).or_insert(0);
                    let current = friends.iter().find(|f| f.id == *pick).map(|f| f.name.clone()).unwrap_or_default();
                    egui::ComboBox::from_id_salt(("team-invite", id))
                        .width(160.)
                        .selected_text(style::text(current, 10., Color32::WHITE))
                        .show_ui(ui, |ui| {
                            for f in friends {
                                ui.selectable_value(pick, f.id, &f.name);
                            }
                        });
                    let who = *pick;
                    if style::small(ui, L::get("ui.social.invite"), true).clicked() && who > 0 {
                        *action = Some(Box::new(move |s, _| {
                            Some(Reply::Error(L::get(if s.invite(id, who) { "ui.social.invited" } else { "ui.social.failed" })))
                        }));
                    }
                });
            }
            if let Some(members) = self.lists.as_ref().and_then(|l| l.members.get(&id)) {
                ui.add_space(4.);
                egui::Frame::new().inner_margin(egui::Margin { left: 10, right: 0, top: 0, bottom: 0 }).show(ui, |ui| {
                    for m in members {
                        let (who, name) = (m.id, m.name.clone());
                        row(ui, m.name.clone(), |ui| {
                            if owner && who != user && style::small(ui, L::get("ui.social.remove"), false).clicked() {
                                self.confirmation = Some((
                                    L::get_args("ui.social.remove_member_sure", &[name.clone().into(), team.name.clone().into()]),
                                    change(move |s| s.remove_member(id, who)),
                                ));
                            }
                            if style::small(ui, L::get("ui.profile.open"), false).clicked() {
                                *action = player::open(who, api, &self.player_lifetime);
                            }
                        });
                    }
                });
            }
        });
        ui.add_space(6.);
    }
}
