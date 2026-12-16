//! Community > Text (MainWindow.xaml "SUB-TAB: TEKST"): on the left the players online and the conversations, on the
//! right the chosen conversation with its messages and the box to type in.
use super::style::{self, white, RED, TEAL};
use super::{open_chat, page, player, Api, Chat, Community, Reply, Request};
use eframe::egui::{self, Color32, CornerRadius, Margin};
use pitcrew_services::phrases::L;
use std::time::Instant;

/// Truncate(text, 25): the start of the last message after the partner's name.
fn truncate(text: &str, max: usize) -> String {
    if text.chars().count() <= max {
        text.to_owned()
    } else {
        format!("{}...", text.chars().take(max).collect::<String>())
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum UserAction {
    Profile,
    Message,
    Friend,
    Mute,
    Block,
}

impl UserAction {
    const MENU: [(Self, &'static str); 5] = [
        (Self::Profile, "ui.profile.open"),
        (Self::Message, "ui.relationship.send_message"),
        (Self::Friend, "ui.relationship.add_friend"),
        (Self::Mute, "ui.relationship.mute"),
        (Self::Block, "ui.relationship.block"),
    ];

    fn request(self, api: &Api, id: i32, name: &str, lifetime: &std::sync::Arc<()>) -> Option<Request> {
        let auth = api.capability_auth()?;
        if id <= 0 || id == auth.user { return None; }
        match self {
            Self::Profile => player::open(id, api, lifetime),
            Self::Message => {
                let name = name.to_owned();
                Some(Box::new(move |_, a| Chat::direct(a, id, name).map(Reply::Chat)))
            }
            Self::Friend => Some(player::ask_friend(id)),
            Self::Mute | Self::Block => {
                let (relation, label) = if self == Self::Mute {
                    ("muted", "ui.relationship.muted")
                } else {
                    ("blocked", "ui.relationship.blocked")
                };
                Some(Box::new(move |_, a| {
                    Some(if a.moderate_for_profile(&auth, id, relation) {
                        Reply::Changed(L::get_args("ui.relationship.user_action", &[L::get(label).into()]))
                    } else {
                        Reply::Error(L::get("ui.relationship.action_failed"))
                    })
                }))
            }
        }
    }
}

impl Community {
    pub(super) fn text_page(&mut self, ui: &mut egui::Ui, api: &Api, action: &mut Option<Request>) {
        let busy = self.request.is_some();
        let own = api.user_id().unwrap_or_default();
        page(ui, 8, |ui| {
            if !self.status.is_empty() {
                style::label(ui, self.status.clone(), 10., TEAL);
                ui.add_space(4.);
            }
            let height = style::page_height(ui, 220.);
            ui.horizontal_top(|ui| {
                ui.spacing_mut().item_spacing.x = 0.;
                // LEFT PANEL: Online Users + Conversations (Width 200, #10FFFFFF)
                egui::Frame::new()
                    .fill(white(0x10))
                    .corner_radius(CornerRadius { nw: 8, sw: 8, ne: 0, se: 0 })
                    .show(ui, |ui| {
                        ui.set_width(200.);
                        ui.set_height(height);
                        ui.vertical(|ui| {
                            ui.spacing_mut().item_spacing.y = 0.;
                            egui::Frame::new().inner_margin(Margin { left: 8, right: 8, top: 8, bottom: 4 }).show(ui, |ui| {
                                style::bold(ui, L::get("x.online_players"), 9., TEAL);
                            });
                            egui::ScrollArea::vertical().id_salt("chat-online").max_height(120.).show(ui, |ui| {
                                ui.set_width(200.);
                                if busy { ui.disable(); }
                                match self.lists.as_ref().map(|l| l.online.as_ref()) {
                                    None => note(ui, L::get("x.loading"), 10., white(0x60)),
                                    Some(None) => note(ui, L::get("ui.chat.online_load_error"), 9., style::ERROR),
                                    Some(Some(users)) if users.is_empty() => note(ui, L::get("ui.chat.no_players_online"), 10., white(0x60)),
                                    Some(Some(users)) => {
                                        for user in users {
                                            let icon = if user.app { "🎮" } else { "🌐" };
                                            let click = style::list_button(ui, format!("{icon} {}", user.name), 10., Color32::TRANSPARENT, (8, 3));
                                            if user.id <= 0 || user.id == own { continue; }
                                            if click.clicked() && !busy {
                                                *action = UserAction::Message.request(api, user.id, &user.name, &self.player_lifetime);
                                            }
                                            click.context_menu(|ui| {
                                                ui.add_enabled_ui(!busy, |ui| {
                                                    for (item, key) in UserAction::MENU {
                                                        if item == UserAction::Friend { ui.separator(); }
                                                        if ui.button(L::get(key)).clicked() {
                                                            *action = item.request(api, user.id, &user.name, &self.player_lifetime);
                                                            ui.close_menu();
                                                        }
                                                    }
                                                });
                                            });
                                        }
                                    }
                                }
                            });
                            egui::Frame::new().inner_margin(Margin { left: 8, right: 8, top: 10, bottom: 4 }).show(ui, |ui| {
                                style::bold(ui, L::get("x.messages"), 9., RED);
                            });
                            egui::ScrollArea::vertical().id_salt("chat-conversations").auto_shrink([false, false]).show(ui, |ui| {
                                ui.set_width(200.);
                                if busy { ui.disable(); }
                                match self.lists.as_ref().map(|l| l.conversations.as_ref()) {
                                    None => note(ui, L::get("x.no_messages"), 10., white(0x60)),
                                    Some(None) => note(ui, L::get("ui.chat.conversations_load_error"), 9., style::ERROR),
                                    Some(Some(list)) if list.is_empty() => note(ui, L::get("ui.chat.no_conversations"), 9., white(0x60)),
                                    Some(Some(list)) => {
                                        for c in list {
                                            let icon = if c.unread > 0 { "🔴" } else { "💬" };
                                            let active = self.chat.as_ref().is_some_and(|chat| chat.id == c.id);
                                            let fill = if active { style::alpha(RED, 0x20) } else { Color32::TRANSPARENT };
                                            let line = format!("{icon} {}: {}", c.partner, truncate(&c.last, 25));
                                            if style::list_button(ui, line, 10., fill, (8, 4)).clicked() {
                                                *action = Some(open_chat(c.id, c.partner.clone(), c.peer));
                                            }
                                        }
                                    }
                                }
                            });
                        });
                    });

                // RIGHT PANEL: Chat Messages (#08FFFFFF)
                let width = ui.available_width();
                egui::Frame::new()
                    .fill(white(0x08))
                    .corner_radius(CornerRadius { nw: 0, sw: 0, ne: 8, se: 8 })
                    .show(ui, |ui| {
                        ui.set_width(width);
                        ui.set_height(height);
                        ui.vertical(|ui| {
                            ui.spacing_mut().item_spacing.y = 0.;
                            egui::Frame::new()
                                .fill(white(0x10))
                                .corner_radius(CornerRadius { nw: 0, sw: 0, ne: 8, se: 0 })
                                .inner_margin(Margin::symmetric(10, 6))
                                .show(ui, |ui| {
                                    ui.set_width(ui.available_width());
                                    let title = match &self.chat {
                                        Some(chat) => format!("💬 {}", chat.title),
                                        None => L::get("x.select_a_conversation"),
                                    };
                                    ui.add(egui::Label::new(style::text(title, 12., Color32::WHITE).strong()).truncate().selectable(false));
                                });
                            let messages_height = (ui.available_height() - 46.).max(60.);
                            egui::Frame::new().inner_margin(Margin::symmetric(8, 4)).show(ui, |ui| {
                                egui::ScrollArea::vertical()
                                    .id_salt(("chat-messages", self.chat.as_ref().map(Chat::key)))
                                    .max_height(messages_height)
                                    .min_scrolled_height(messages_height)
                                    .auto_shrink([false, false])
                                    .stick_to_bottom(true)
                                    .show(ui, |ui| messages(ui, self.chat.as_ref()));
                            });
                            // Input Area (Margin 8,4,8,8)
                            egui::Frame::new().inner_margin(Margin { left: 8, right: 8, top: 4, bottom: 8 }).show(ui, |ui| {
                                ui.horizontal(|ui| {
                                    let open = self.chat.is_some();
                                    let send_width = 44.;
                                    let field_width = (ui.available_width() - send_width - 4.).max(60.);
                                    let mut enter = false;
                                    ui.add_enabled_ui(open, |ui| {
                                        let edit = egui::TextEdit::singleline(&mut self.draft)
                                            .id_salt(("chat-draft", self.chat.as_ref().map(Chat::key)))
                                            .desired_width(field_width - 16.);
                                        let field = style::field(ui, edit, white(0x15));
                                        if open && self.focus_chat {
                                            field.request_focus();
                                            self.focus_chat = false;
                                        }
                                        enter = field.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter));
                                    });
                                    ui.add_space(4.);
                                    let send = style::button_colored(ui, "📤", 14., style::alpha(RED, 0x30), Color32::WHITE, (10., 4.), open && !busy);
                                    if (send.clicked() || enter) && !busy && !self.draft.trim().is_empty() {
                                        if let (Some(chat), Some(auth)) = (&self.chat, api.capability_auth()) {
                                            let (id, peer) = (chat.id, chat.peer);
                                            let text = self.draft.clone();
                                            *action = Some(Box::new(move |_, a| {
                                                let (id, sent) = a.send_chat_for_profile(&auth, id, peer, text.trim());
                                                Some(Reply::Sent { id, text, sent })
                                            }));
                                            self.focus_chat = true;
                                        }
                                    }
                                });
                            });
                        });
                    });
            });
        });
        // Without the live connection the open conversation is read again every 8 seconds
        if let Some(chat) = &self.chat {
            if !busy
                && chat.id > 0
                && action.is_none()
                && !self.activity.connected
                && self.next_poll.is_some_and(|time| time <= Instant::now())
            {
                *action = Some(chat.reload());
            }
        }
    }
}

fn note(ui: &mut egui::Ui, text: String, size: f32, color: Color32) {
    egui::Frame::new().inner_margin(Margin::symmetric(8, 4)).show(ui, |ui| {
        style::label(ui, text, size, color);
    });
}

/// The messages: mine on the right on #15E63946, the other's on the left on #10FFFFFF, each with "name · date time".
fn messages(ui: &mut egui::Ui, chat: Option<&Chat>) {
    let centered = |ui: &mut egui::Ui, text: String, size: f32, color: Color32| {
        ui.add_space(20.);
        ui.vertical_centered(|ui| style::label(ui, text, size, color));
    };
    let Some(chat) = chat else {
        centered(ui, L::get("x.choose_a_user_or_conversation_to_chat"), 11., white(0x60));
        return;
    };
    let Some(list) = &chat.messages else {
        centered(ui, L::get("ui.chat.messages_load_error"), 10., style::ERROR);
        return;
    };
    if list.is_empty() {
        centered(ui, L::get("ui.chat.no_messages"), 11., white(0x60));
        return;
    }
    let width = ui.available_width();
    for m in list {
        let layout = if m.mine {
            egui::Layout::right_to_left(egui::Align::Min)
        } else {
            egui::Layout::left_to_right(egui::Align::Min)
        };
        ui.add_space(2.);
        ui.allocate_ui_with_layout(egui::vec2(width, 0.), layout, |ui| {
            egui::Frame::new()
                .fill(if m.mine { style::alpha(RED, 0x15) } else { white(0x10) })
                .corner_radius(6)
                .inner_margin(Margin::symmetric(8, 4))
                .show(ui, |ui| {
                    ui.set_max_width((width - 56.).max(80.));
                    ui.vertical(|ui| {
                        ui.spacing_mut().item_spacing.y = 1.;
                        style::label(ui, format!("{} · {}", m.sender, style::date_time(&m.when)), 9., white(0x60));
                        style::label(ui, m.body.clone(), 11., Color32::WHITE);
                    });
                });
        });
        ui.add_space(2.);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use super::super::{notifications, tests::signed};

    #[test]
    fn online_menu_skips_self_and_sends_only_the_chosen_relationship() {
        let (server, api) = signed();
        let social = notifications::client_for(&api.capability_auth().unwrap());
        let lifetime = std::sync::Arc::new(());
        for (item, _) in UserAction::MENU {
            assert!(item.request(&api, 42, "A", &lifetime).is_none());
        }
        for item in [UserAction::Friend, UserAction::Mute, UserAction::Block] {
            server.push(200, r#"{"status":"sent"}"#);
            let request = item.request(&api, 45, "Sam", &lifetime).unwrap();
            assert!(matches!(request(&social, &api), Some(Reply::Changed(_))));
        }
        let calls = server.take();
        assert_eq!(calls.len(), 3);
        assert_eq!(calls[0].target, "/api/friends/requests");
        assert_eq!(calls[0].text(), r#"{"target_user_id":45}"#);
        for (call, kind) in calls[1..].iter().zip(["muted", "blocked"]) {
            assert_eq!(call.target, "/api/users/relationships");
            let body: serde_json::Value = serde_json::from_str(&call.text()).unwrap();
            assert_eq!(body["type"], kind);
            assert_eq!(body["target_user_id"], 45);
        }
    }

    #[test]
    fn the_last_message_is_cut_after_25_letters() {
        assert_eq!(truncate("short", 25), "short");
        assert_eq!(truncate(&"é".repeat(30), 25), format!("{}...", "é".repeat(25)));
    }
}
