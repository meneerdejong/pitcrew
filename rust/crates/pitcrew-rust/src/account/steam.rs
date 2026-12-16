use super::look;
use eframe::egui;
use pitcrew_services::{api::PitCrewApiClient, phrases::L};
use std::sync::{mpsc, Arc};
#[derive(Default)]
pub(super) struct Steam {
    name: Option<String>,
    checked: bool,
    wait_return: bool,
    lost_focus: bool,
    status: Option<String>,
    request: Option<mpsc::Receiver<Reply>>,
}
enum Reply {
    State(Option<String>),
    Open(Option<String>),
    Error,
}
fn web_url(s: &str) -> bool {
    let Ok(url) = url::Url::parse(s) else {
        return false;
    };
    if !url.username().is_empty() || url.password().is_some() || url.host().is_none() {
        return false;
    }
    url.scheme() == "https"
        || url.scheme() == "http"
            && match url.host() {
                Some(url::Host::Ipv4(ip)) => ip.is_loopback(),
                Some(url::Host::Ipv6(ip)) => ip.is_loopback(),
                Some(url::Host::Domain("localhost")) => true,
                _ => false,
            }
}
impl Steam {
    fn fetch(
        &mut self,
        api: &Arc<PitCrewApiClient>,
        call: impl FnOnce(&PitCrewApiClient) -> Reply + Send + 'static,
    ) {
        let (tx, rx) = mpsc::sync_channel(1);
        self.request = Some(rx);
        let api = api.clone();
        std::thread::spawn(move || {
            let _ = tx.send(call(&api));
        });
    }
    pub fn ui(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>) {
        if !api.is_logged_in() {
            return;
        }
        if let Some(rx) = &self.request {
            match rx.try_recv() {
                Ok(reply) => {
                    self.request = None;
                    match reply {
                        Reply::State(name) => {
                            self.name = name;
                            self.checked = true;
                        }
                        Reply::Open(Some(url)) if web_url(&url) => {
                            ui.ctx().open_url(egui::OpenUrl::new_tab(url));
                            self.wait_return = true;
                            self.lost_focus = false;
                        }
                        _ => {
                            self.status = Some(L::get("ui.account.rename_offline"));
                        }
                    }
                }
                Err(mpsc::TryRecvError::Disconnected) => {
                    self.request = None;
                    self.status = Some(L::get("ui.account.rename_offline"));
                }
                _ => {}
            }
        }
        let focused = ui.ctx().input(|i| i.focused);
        if self.wait_return && !focused {
            self.lost_focus = true;
        }
        if self.wait_return && self.lost_focus && focused {
            self.wait_return = false;
            self.checked = false;
        }
        if !self.checked && self.request.is_none() {
            self.checked = true;
            self.fetch(api, |api| Reply::State(api.get_steam_name()));
        }
        // Steam (MainWindow.Steam): why, then the link state and the button on one row.
        ui.add_space(10.);
        look::text(ui, L::get("ui.account.steam_why"), 9., 0x80);
        ui.add_space(2.);
        ui.horizontal_wrapped(|ui| {
            let state = match &self.name {
                Some(name) => L::get("ui.account.steam_linked")
                    .replace("{0}", if name.is_empty() { "Steam" } else { name }),
                None => L::get("ui.account.steam_not_linked"),
            };
            ui.label(egui::RichText::new(state).size(11.).color(egui::Color32::WHITE));
            ui.add_space(4.);
            ui.add_enabled_ui(self.request.is_none(), |ui| {
                let caption = L::get(if self.name.is_some() {
                    "ui.account.steam_disconnect"
                } else {
                    "ui.account.steam_connect"
                });
                if look::button(ui, caption, look::white(0x40), egui::Color32::WHITE).clicked() {
                    self.status = None;
                    if self.name.is_some() {
                        self.fetch(api, |api| {
                            if api.unlink_steam() {
                                Reply::State(api.get_steam_name())
                            } else {
                                Reply::Error
                            }
                        });
                    } else {
                        let lang = L::lang();
                        self.fetch(api, move |api| Reply::Open(api.get_steam_link_url(&lang)));
                    }
                }
                // PitCrew RUST: look again after linking in the browser.
                if look::link(ui, "🔄", 11., look::TEAL)
                    .on_hover_text(L::get("x.refresh"))
                    .clicked()
                {
                    self.checked = false;
                }
            });
            if self.request.is_some() {
                ui.spinner();
            }
        });
        if let Some(s) = &self.status {
            look::text(ui, s, 10., 0xCC);
        }
    }
}
#[cfg(test)]
mod tests {
    #[test]
    fn the_system_browser_only_opens_a_web_login_or_local_fixture() {
        for u in [
            "https://steamcommunity.com/openid/login",
            "http://127.0.0.1:5000/link",
            "http://[::1]/link",
        ] {
            assert!(super::web_url(u));
        }
        for u in [
            "file:///tmp/fixture",
            "data:text/plain,foo",
            "steam://run/123",
            "http://example.org/link",
            "https://user@example.com/path",
        ] {
            assert!(!super::web_url(u));
        }
    }
}
