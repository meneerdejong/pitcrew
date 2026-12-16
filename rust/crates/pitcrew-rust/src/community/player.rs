//! A player card is visible only to the same signed-in profile that requested it.
use super::{button, change, Api, Chat, Reply, Request};
use eframe::egui;
use pitcrew_services::{
    api::{social::PlayerPage, PitCrewApiClient, SetupCapabilityAuth},
    phrases::L,
    storage::DateTime,
};
use std::sync::{Arc, Weak};

pub(super) struct Card {
    viewer: Weak<SetupCapabilityAuth>,
    page: PlayerPage,
    sessions: Vec<(String, String)>,
}

pub(super) fn open(id: i32, api: &Api, lifetime: &Arc<()>) -> Option<Request> {
    let viewer = api.capability_auth()?;
    let lifetime = Arc::downgrade(lifetime);
    Some(Box::new(move |social, api| {
        let active = || {
            lifetime.strong_count() > 0
                && api
                    .capability_auth()
                    .is_some_and(|a| Arc::ptr_eq(&a, &viewer))
        };
        if !active() {
            return None;
        }
        let page = social.player(id)?;
        if page.id != id || !active() {
            return None;
        }
        let sessions = if page.sessions_hidden {
            Vec::new()
        } else {
            let response = api.get_community_user_sessions_for_profile(id, &viewer);
            response
                .as_ref()
                .and_then(|v| v["sessions"].as_array())
                .into_iter()
                .flatten()
                .take(10)
                .map(|r| {
                    (
                        r["track_name"].as_str().unwrap_or_default().into(),
                        r["car_name"].as_str().unwrap_or_default().into(),
                    )
                })
                .collect()
        };
        active().then(|| {
            Reply::Player(Card {
                viewer: Arc::downgrade(&viewer),
                page,
                sessions,
            })
        })
    }))
}

pub(super) fn ask_friend(id: i32) -> Request {
    Box::new(move |s, _| {
        s.ask_friend(id).map(|status| {
            Reply::Changed(L::get(if status == "friends" {
                "ui.social.now_friends"
            } else {
                "ui.social.request_sent"
            }))
        })
    })
}

fn short_date(value: &str, language: &str) -> Option<String> {
    let value = DateTime::try_parse(value)?.to_seconds_text();
    let (year, month, day) = (&value[..4], &value[5..7], &value[8..10]);
    let m = month.trim_start_matches('0');
    let d = day.trim_start_matches('0');
    Some(match language {
        "en" => format!("{m}/{d}/{year}"),
        "es" => format!("{d}/{m}/{year}"),
        "ja" => format!("{year}/{month}/{day}"),
        "ko" => format!("{year}. {m}. {d}."),
        "de" | "ru" => format!("{day}.{month}.{year}"),
        "pl" => format!("{d}.{month}.{year}"),
        "nl" => format!("{day}-{month}-{year}"),
        _ => format!("{day}/{month}/{year}"),
    })
}

impl Card {
    pub(super) fn current(&self, api: &PitCrewApiClient) -> bool {
        api.capability_auth()
            .is_some_and(|a| self.viewer.ptr_eq(&Arc::downgrade(&a)))
    }
    pub(super) fn show(&self, ctx: &egui::Context, enabled: bool) -> (bool, Option<Request>) {
        let mut open = true;
        let mut action: Option<Request> = None;
        let page = &self.page;
        let hidden = L::get("ui.profile.hidden");
        egui::Window::new(&page.name)
            .id(egui::Id::new("social-player-card"))
            .default_size([440., 510.])
            .collapsible(false)
            .vscroll(true)
            .open(&mut open)
            .show(ctx, |ui| {
                if let Some(date) = short_date(&page.since, &L::lang()) {
                    ui.weak(L::get_args("ui.profile.member_since", &[date.into()]));
                }
                let id = page.id;
                let request = page.request_id;
                ui.add_enabled_ui(enabled, |ui| {
                    ui.horizontal_wrapped(|ui| {
                        if page.relation == "none" && button(ui, "ui.social.add_friend") {
                            action = Some(ask_friend(id));
                        }
                        if page.relation == "received" && button(ui, "ui.social.accept") {
                            action = Some(Box::new(move |s, _| {
                                s.accept_friend(request)
                                    .then(|| Reply::Changed(L::get("ui.social.now_friends")))
                            }));
                        }
                        if matches!(page.relation.as_str(), "sent" | "received")
                            && button(
                                ui,
                                if page.relation == "sent" {
                                    "ui.social.cancel"
                                } else {
                                    "ui.social.decline"
                                },
                            )
                        {
                            action = Some(change(move |s| s.drop_friend_request(request)));
                        }
                        if page.relation != "self" && button(ui, "ui.social.message") {
                            let name = page.name.clone();
                            action = Some(Box::new(move |_, a| {
                                Chat::direct(a, id, name).map(Reply::Chat)
                            }));
                        }
                    })
                });
                ui.separator();
                ui.strong(L::get("ui.profile.stats"));
                if let Some(stats) = &page.stats {
                    for (key, value) in stats {
                        ui.label(format!("{}  {value}", L::get(&format!("ui.profile.{key}"))));
                    }
                } else {
                    ui.weak(&hidden);
                }
                section(ui, "ui.profile.teams", page.teams.as_deref(), &hidden);
                ui.separator();
                ui.strong(L::get("ui.profile.recent"));
                if page.sessions_hidden {
                    ui.weak(&hidden);
                } else if self.sessions.is_empty() {
                    ui.weak(L::get("ui.profile.no_sessions"));
                } else {
                    for (track, car) in &self.sessions {
                        ui.label(format!("{track} · {car}"));
                    }
                }
                section(ui, "ui.profile.presets", page.presets.as_deref(), &hidden);
            });
        (open, action)
    }
}
fn section(ui: &mut egui::Ui, key: &str, rows: Option<&[String]>, hidden: &str) {
    ui.separator();
    ui.strong(L::get(key));
    if let Some(rows) = rows {
        for row in rows {
            ui.label(row);
        }
    } else {
        ui.weak(hidden);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{community::notifications::client_for, profile_sync::test_server::TestServer};
    use serde_json::json;

    #[test]
    fn only_visible_sessions_are_requested_and_only_ten_survive_a_profile_open() {
        let server = TestServer::start();
        let api = Arc::new(PitCrewApiClient::new());
        api.set_base_url(&server.url());
        server.push(
            200,
            r#"{"user_id":42,"username":"driver","token":"session-fixture"}"#,
        );
        assert!(api.login("driver", "fixture", None).success);
        server.take();
        let social = client_for(&api.capability_auth().unwrap());
        let lifetime = Arc::new(());
        for privacy in [Some(true), None, Some(false)] {
            let mut player = json!({"id":9,"username":"Test player","created_at":"Tue, 03 Feb 2026 10:00:00 GMT","relation":"received","request_id":17});
            if let Some(hidden) = privacy {
                player["sessions_hidden"] = json!(hidden);
            }
            server.push(200, &json!({"success":true,"player":player}).to_string());
            if privacy == Some(false) {
                let rows: Vec<_> = (0..15).map(|i|json!({"track_name":format!("Track {i}"),"car_name":format!("Car {i}")})).collect();
                server.push(200, &json!({"sessions":rows}).to_string());
            }
            let Some(Reply::Player(card)) = open(9, &api, &lifetime).unwrap()(&social, &api) else {
                panic!("missing player card")
            };
            let calls = server.take();
            assert!(card.current(&api));
            assert_eq!(calls[0].target, "/api/players/9");
            assert_eq!(
                short_date(&card.page.since, "nl").as_deref(),
                Some("03-02-2026")
            );
            if privacy == Some(false) {
                assert_eq!(calls.len(), 2);
                assert_eq!(calls[1].target, "/api/community/profile/9/sessions");
                assert_eq!(
                    calls[1].header("Authorization"),
                    Some("Bearer session-fixture")
                );
                assert_eq!(card.sessions.len(), 10);
                assert_eq!(card.sessions[9], ("Track 9".into(), "Car 9".into()));
            } else {
                assert_eq!(calls.len(), 1);
                assert!(card.page.sessions_hidden && card.sessions.is_empty());
            }
        }
        let queued = open(9, &api, &lifetime).unwrap();
        drop(lifetime);
        assert!(queued(&social, &api).is_none());
        assert!(server.take().is_empty());
        let alive = Arc::new(());
        let pending = open(9, &api, &alive).unwrap();
        api.logout(); // Same API handle; an old request cannot load the next player's card.
        server.take();
        assert!(pending(&social, &api).is_none());
        assert!(server.take().is_empty());
    }
}
