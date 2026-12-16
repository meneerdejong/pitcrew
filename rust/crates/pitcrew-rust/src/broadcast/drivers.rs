//! The driver directory below the Paddock feed, and Fred's public session reports.
use super::fred_page::{dialogue, int, lap_table, s};
use crate::engineering::style::{self, GOLD, TEAL};
use eframe::egui::{self, Color32};
use pitcrew_services::{
    api::{PitCrewApiClient, SetupCapabilityAuth},
    phrases::L,
    storage::telemetry_models::SyncLapTime,
};
use serde_json::Value;
use std::{
    sync::{mpsc, Arc, Weak},
    time::Duration,
};

#[derive(Default, Copy, Clone, PartialEq, Eq)]
enum Page {
    #[default]
    Directory,
    Profile(i32),
    Report(i32, i32),
}

enum Content {
    Drivers(Vec<Value>),
    Profile(Value, Option<Vec<Value>>),
    Report(String, String, Vec<SyncLapTime>),
}

fn id(v: &Value) -> Option<i32> {
    i32::try_from(int(v, "id")).ok().filter(|n| *n > 0)
}
fn lap(v: &Value) -> Option<SyncLapTime> {
    let time = s(v, "lap_time").parse::<f32>().ok()?;
    let number = i32::try_from(int(v, "lap_number")).ok()?;
    (time.is_finite() && time > 0. && number > 0).then(|| SyncLapTime {
        lap_number: number,
        lap_time: time,
        valid: v["valid"].as_bool().unwrap_or_else(|| int(v, "valid") == 1),
        ..Default::default()
    })
}

impl Page {
    fn fetch(self, api: &PitCrewApiClient, viewer: &Arc<SetupCapabilityAuth>) -> Option<Content> {
        let current = || {
            api.capability_auth()
                .is_some_and(|auth| Arc::ptr_eq(&auth, viewer))
        };
        if !current() {
            return None;
        }
        let result = match self {
            Self::Directory => {
                let mut reply = api.community_profiles_as(viewer)?;
                Content::Drivers(serde_json::from_value(reply["profiles"].take()).ok()?)
            }
            Self::Profile(user) => {
                let profile = api.community_profile_as(user, viewer)?["profile"].take();
                if id(&profile) != Some(user) || !current() {
                    return None;
                }
                let mut response = api.get_community_user_sessions_for_profile(user, viewer)?;
                let sessions = if response["hidden"] == true {
                    None
                } else {
                    Some(serde_json::from_value(response["sessions"].take()).ok()?)
                };
                Content::Profile(profile, sessions)
            }
            Self::Report(user, session) => {
                let data = api.community_report_as(user, session, viewer)?;
                let meta = data.get("session")?.as_object()?;
                if id(&data["session"]).is_some_and(|n| n != session)
                    || meta
                        .get("user_id")
                        .is_some_and(|_| int(&data["session"], "user_id") != i64::from(user))
                {
                    return None;
                }
                let title = format!(
                    "{} · {}",
                    s(&data["session"], "track_name"),
                    s(&data["session"], "car_name")
                );
                let laps = data["laps"]
                    .as_array()
                    .into_iter()
                    .flatten()
                    .filter_map(lap)
                    .collect();
                Content::Report(title, s(&data, "advice"), laps)
            }
        };
        current().then_some(result)
    }
}

#[derive(Default)]
pub struct Drivers {
    viewer: Weak<SetupCapabilityAuth>,
    page: Page,
    pending: Option<mpsc::Receiver<Option<Content>>>,
    shown: Option<Content>,
    filter: String,
}

impl Drivers {
    fn switch(
        &mut self,
        page: Page,
        api: &Arc<PitCrewApiClient>,
        viewer: Arc<SetupCapabilityAuth>,
    ) {
        self.viewer = Arc::downgrade(&viewer);
        self.shown = None;
        self.page = page;
        let (tx, rx) = mpsc::sync_channel(1);
        self.pending = Some(rx);
        let api = api.clone();
        std::thread::spawn(move || {
            let _ = tx.send(page.fetch(&api, &viewer));
        });
    }
    pub fn ui(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>, search: &str) {
        let Some(viewer) = api.capability_auth() else {
            *self = Self::default();
            return;
        };
        let filter = search.trim().to_lowercase();
        if !self.viewer.ptr_eq(&Arc::downgrade(&viewer))
            || self.filter != filter && self.page != Page::Directory
        {
            self.switch(Page::Directory, api, viewer.clone());
        }
        self.filter = filter;
        ui.separator();
        ui.label(style::text(L::get("x.community_drivers"), 12., GOLD).strong());
        if let Some((back, key)) = match self.page {
            Page::Directory => None,
            Page::Profile(_) => Some((Page::Directory, "ui.fred.back_to_drivers")),
            Page::Report(user, _) => Some((Page::Profile(user), "ui.fred.back_to_profile")),
        } {
            if ui.link(L::get(key)).clicked() {
                self.switch(back, api, viewer.clone());
            }
        }
        if let Some(rx) = &self.pending {
            match rx.try_recv() {
                Err(mpsc::TryRecvError::Empty) => {
                    ui.spinner();
                    ui.ctx().request_repaint_after(Duration::from_millis(100));
                    return;
                }
                result => {
                    self.shown = result.ok().flatten();
                    self.pending = None;
                }
            }
        }
        let mut next = None;
        match &self.shown {
            None => {
                ui.weak(L::get("ui.setup.community.offline"));
                if ui.button(L::get("x.refresh")).clicked() {
                    next = Some(self.page);
                }
            }
            Some(Content::Drivers(list)) => {
                let mut count = 0;
                for u in list {
                    let Some(user) = id(u) else { continue };
                    let name = s(u, "username");
                    if name.is_empty() || !name.to_lowercase().contains(&self.filter) {
                        continue;
                    }
                    count += 1;
                    // The directory endpoint also returns ratings of users who hide stats.
                    // Only the detail endpoint knows what this viewer may see.
                    if ui
                        .selectable_label(false, style::text(name, 12., TEAL).strong())
                        .clicked()
                    {
                        next = Some(Page::Profile(user));
                    }
                }
                if count == 0 {
                    ui.weak(L::get("ui.fred.no_drivers_found"));
                }
            }
            Some(Content::Profile(who, sessions)) => {
                ui.heading(s(who, "username"));
                let Some(user) = id(who) else { return };
                if who["xp_level"].is_null() {
                    ui.weak(L::get("ui.profile.hidden"));
                } else {
                    ui.horizontal_wrapped(|ui| {
                        for (label, k) in [
                            ("ui.fred.stat_level", "xp_level"),
                            ("ui.fred.stat_class", "safety_class"),
                            ("ui.fred.stat_total_xp", "total_xp"),
                            ("ui.fred.stat_sessions", "sessions_completed"),
                            ("ui.fred.stat_laps", "total_laps"),
                        ] {
                            ui.group(|ui| {
                                ui.vertical(|ui| {
                                    ui.small(L::get(label));
                                    ui.colored_label(TEAL, s(who, k));
                                });
                            });
                        }
                    });
                }
                ui.label(style::text(L::get("ui.fred.sessions_header"), 11., GOLD).strong());
                match sessions {
                    None => {
                        ui.weak(L::get("ui.profile.hidden"));
                    }
                    Some(list) if list.is_empty() => {
                        ui.weak(L::get("ui.profile.no_sessions"));
                    }
                    Some(list) => {
                        for sess in list {
                            let Some(session) = id(sess) else { continue };
                            let laps = L::get_args(
                                "ui.fred.session_laps",
                                &[s(sess, "car_name").into(), int(sess, "total_laps").into()],
                            );
                            let date = s(sess, "created_at");
                            let label = format!(
                                "{}   {}  {}",
                                date.get(..10).unwrap_or(&date),
                                s(sess, "track_name"),
                                laps
                            );
                            if ui
                                .selectable_label(false, style::text(label, 11., Color32::WHITE))
                                .clicked()
                            {
                                next = Some(Page::Report(user, session));
                            }
                        }
                    }
                }
            }
            Some(Content::Report(title, text, laps)) => {
                ui.label(style::text(title, 14., GOLD).strong());
                if !text.trim().is_empty() && text != "—" {
                    dialogue(ui, &text.replace("\r\n", "\n"), true);
                } else {
                    ui.weak(L::get("coach.report.no_data"));
                }
                lap_table(ui, laps);
            }
        }
        if let Some(page) = next {
            self.switch(page, api, viewer);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile_sync::test_server::TestServer;

    #[test]
    fn public_reports_respect_visibility_and_the_viewer_who_opened_them() {
        let server = TestServer::start();
        let api = PitCrewApiClient::new();
        api.set_base_url(&server.url());
        server.push(
            200,
            r#"{"user_id":42,"username":"viewer","token":"test-only"}"#,
        );
        assert!(api.login("viewer", "test", None).success);
        let auth = api.capability_auth().unwrap();
        server.push(200, r#"{"profiles":[{"id":7,"username":"Racer"}]}"#);
        assert!(
            matches!(Page::Directory.fetch(&api,&auth),Some(Content::Drivers(rows)) if rows.len()==1)
        );
        server.push(200, r#"{"profile":{"id":7,"username":"Racer"}}"#);
        server.push(200, r#"{"sessions":[{"id":1}],"hidden":true}"#);
        assert!(matches!(
            Page::Profile(7).fetch(&api, &auth),
            Some(Content::Profile(_, None))
        ));
        server.push(
            200,
            r#"{"profile":{"id":7,"username":"Racer","total_laps":12}}"#,
        );
        server.push(200, r#"{"sessions":[{"id":"13","track_name":"Spa"}]}"#);
        assert!(
            matches!(Page::Profile(7).fetch(&api,&auth),Some(Content::Profile(_,Some(rows))) if id(&rows[0])==Some(13))
        );
        server.push(200,r#"{"session":{"track_name":"Spa","car_name":"GT3"},"advice":"Fred: hello","laps":[{"lap_number":1,"lap_time":"87.4","valid":1},{"lap_number":2,"lap_time":86,"valid":false}]}"#);
        let Some(Content::Report(title, commentary, laps)) = Page::Report(7, 13).fetch(&api, &auth)
        else {
            panic!()
        };
        assert_eq!(title, "Spa · GT3");
        assert_eq!(commentary, "Fred: hello");
        assert!(laps[0].valid && !laps[1].valid);
        let seen = server.take();
        assert_eq!(
            seen.last().unwrap().target,
            "/api/community/profile/7/session/13/report"
        );
        api.logout();
        assert!(Page::Report(7, 13).fetch(&api, &auth).is_none());
        assert!(server.take().is_empty());
    }
}
