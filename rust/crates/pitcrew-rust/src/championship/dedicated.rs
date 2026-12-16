//! Prepare an AMS2 dedicated-server round from the selected championship calendar.
use super::look;
use eframe::egui;
use pitcrew_core::{championship::{vehicle_classes,SeasonRound}, install::steam_library};
use pitcrew_services::{api::wire::base64_encode, phrases::L};
use serde_json::Value;
use std::{
    collections::BTreeMap,
    fs,
    io::{Read, Write},
    path::{Path, PathBuf},
    sync::mpsc,
    time::Duration,
};
use url::Url;

type Attributes = BTreeMap<&'static str, i32>;
#[derive(Clone)]
pub(super) struct Round {
    number: i32,
    display: String,
    class: String,
    track: String,
    drivers: i32,
    laps: i32,
    practice: i32,
    qualifying: i32,
    difficulty: i32,
}
impl Round {
    pub fn from_calendar(r: &SeasonRound, class: &str, drivers: usize, level: i32) -> Self {
        Self {
            number: r.round_number,
            display: r.track_display(),
            class: class.into(),
            track: r.track_key.clone(),
            drivers: drivers as i32,
            laps: if r.has_race { r.laps() } else { 10 },
            practice: if r.has_practice { 15 } else { 0 },
            qualifying: if r.has_qualifying { 10 } else { 0 },
            difficulty: level.clamp(1, 10) * 10,
        }
    }
    fn validate(&self) -> Result<(), String> {
        if self.track.trim().is_empty() {
            return Err(L::get_args("ui.champ.round_no_circuit", &[self.number.into()]));
        }
        if self.class.trim().is_empty() {
            return Err(L::get("ui.champ.pick_class_first"));
        }
        Ok(())
    }
    fn ready(&self) -> String {
        let class = vehicle_classes::find_by_file_name(&self.class)
            .map_or(self.class.as_str(), |c| c.display_name);
        L::get_args("ui.champ.round_ready", &[self.number.into(), self.display.as_str().into(), class.into()])
    }
    fn attributes(&self, track: i32, class: i32) -> Attributes {
        [
            ("TrackId", track),
            ("VehicleClassId", class),
            ("MaxPlayers", 4),
            ("GridSize", (self.drivers + 4).clamp(5, 32)),
            ("PracticeLength", self.practice.max(0)),
            ("QualifyLength", self.qualifying.max(0)),
            ("RaceLength", self.laps.max(1)),
            ("OpponentDifficulty", self.difficulty.clamp(0, 100)),
            ("ServerControlsTrack", 1),
            ("ServerControlsVehicleClass", 1),
            ("ServerControlsVehicle", 0),
            ("MultiClassSlots", 0),
            ("Flags", 8 | 32 | 64 | 128 | 131072 | 524288 | 512),
        ]
        .into()
    }
}
/// Keep the rest of the administrator's file, including comments and unrelated blocks.
fn update_config(source: &str, attrs: &Attributes) -> Result<String, String> {
    let newline = if source.contains("\r\n") {
        "\r\n"
    } else {
        "\n"
    };
    let mut result = String::new();
    let mut found = false;
    let mut in_block = false;
    let mut open = false;
    let mut written = std::collections::BTreeSet::new();
    for line in source.split_inclusive('\n') {
        let trim = line.trim_start_matches('\u{feff}').trim_start();
        if !found
            && trim
                .trim_start_matches('"')
                .starts_with("sessionAttributes")
        {
            let tail = trim
                .trim_start_matches('"')
                .strip_prefix("sessionAttributes")
                .unwrap()
                .trim_start_matches('"')
                .trim_start();
            if tail.starts_with(':')
                || tail.starts_with('=')
                || tail.starts_with('{')
                || tail.trim().is_empty()
            {
                found = true;
                in_block = true;
                open = tail.contains('{');
                result.push_str(line);
                continue;
            }
        }
        if in_block {
            if !open {
                if trim.starts_with('{') {
                    open = true;
                }
                result.push_str(line);
                continue;
            }
            if trim.starts_with('}') {
                for (key, value) in attrs {
                    if !written.contains(*key) {
                        result.push_str(&format!("    \"{key}\" : {value},{newline}"));
                    }
                }
                in_block = false;
            } else if let Some((key, value)) =
                trim.strip_prefix('"').and_then(|s| s.split_once('"'))
            {
                if value.trim_start().starts_with(':') {
                    if key == "VehicleModelId" {
                        continue;
                    }
                    if let Some((expected, num)) = attrs.get_key_value(key) {
                        if written.insert(*expected) {
                            let prefix = &line[..line.len() - trim.len()];
                            result.push_str(&format!("{prefix}\"{key}\" : {num},{newline}"));
                        }
                        continue;
                    }
                }
            }
        }
        result.push_str(line);
    }
    if !found {
        return Err(L::get("ui.ded.no_attr_block"));
    }
    if in_block || !open {
        return Err(L::get("ui.ded.attr_unclosed"));
    }
    Ok(result)
}
fn save_config(path: &Path, attrs: &Attributes) -> Result<(), String> {
    let source = fs::read_to_string(path)
        .map_err(|_| L::get_args("ui.ded.no_cfg", &[path.display().to_string().into()]))?;
    let result = update_config(&source, attrs)?;
    let parent = path
        .parent()
        .ok_or_else(|| L::get("ui.ded.cfg_write_failed"))?;
    let atomic = || -> std::io::Result<()> {
        let mut file = tempfile::NamedTempFile::new_in(parent)?;
        file.as_file()
            .set_permissions(fs::metadata(path)?.permissions())?;
        file.write_all(result.as_bytes())?;
        file.as_file().sync_all()?;
        file.persist(path)?;
        Ok(())
    };
    atomic().map_err(|e| format!("{} {e}", L::get("ui.ded.cfg_write_failed")))
}
fn named_id(v: &Value, name: &str) -> Option<i32> {
    if v.get("name")
        .and_then(Value::as_str)
        .is_some_and(|s| s.eq_ignore_ascii_case(name))
    {
        for key in ["id", "value"] {
            if let Some(id) = v
                .get(key)
                .and_then(Value::as_i64)
                .and_then(|n| i32::try_from(n).ok())
            {
                return Some(id);
            }
        }
    }
    match v {
        Value::Array(a) => a.iter().find_map(|v| named_id(v, name)),
        Value::Object(o) => o.values().find_map(|v| named_id(v, name)),
        _ => None,
    }
}

struct Client {
    origin: Url,
    auth: Option<String>,
    http: ureq::Agent,
}
impl Client {
    fn new(address: &str, user: &str, password: &str) -> Result<Self, String> {
        let address = address.trim();
        let mut origin = Url::parse(&format!(
            "http://{}",
            if address.is_empty() {
                "127.0.0.1:9000"
            } else {
                address
            }
        ))
        .map_err(|_| L::get("ui.ded.session_failed"))?;
        if origin.host_str().is_none()
            || origin.path() != "/"
            || !origin.username().is_empty()
            || origin.password().is_some()
            || origin.query().is_some()
            || origin.fragment().is_some()
        {
            return Err(L::get("ui.ded.session_failed"));
        }
        if origin.port().is_none() && !address.ends_with(":80") {
            origin
                .set_port(Some(9000))
                .map_err(|_| L::get("ui.ded.session_failed"))?;
        }
        let auth = (!user.trim().is_empty()).then(|| {
            format!(
                "Basic {}",
                base64_encode(format!("{}:{password}", user.trim()).as_bytes())
            )
        });
        Ok(Self {
            origin,
            auth,
            http: ureq::AgentBuilder::new()
                .redirects(0)
                .timeout(Duration::from_secs(8))
                .build(),
        })
    }
    fn get(&self, route: &str) -> Result<Vec<u8>, String> {
        let url = self
            .origin
            .join(route)
            .map_err(|_| L::get("ui.ded.session_failed"))?;
        let mut request = self.http.get(url.as_str());
        if let Some(auth) = &self.auth {
            request = request.set("Authorization", auth);
        }
        let reply = request.call().map_err(|e| match e {
            ureq::Error::Status(401 | 403, _) => L::get("ui.ded.need_admin"),
            ureq::Error::Status(code, _) => L::get_args("ui.ded.status", &[i32::from(code).into()]),
            _ => L::get_args(
                "ui.ded.not_running",
                &[
                    self.origin.host_str().unwrap_or_default().into(),
                    i32::from(self.origin.port_or_known_default().unwrap_or(9000)).into(),
                ],
            ),
        })?;
        let mut bytes = Vec::new();
        reply
            .into_reader()
            .take(4 * 1024 * 1024 + 1)
            .read_to_end(&mut bytes)
            .map_err(|_| L::get("ui.ded.session_failed"))?;
        if bytes.len() > 4 * 1024 * 1024 {
            return Err(L::get("ui.ded.session_failed"));
        }
        Ok(bytes)
    }
    fn json(&self, route: &str) -> Result<Value, String> {
        serde_json::from_slice(&self.get(route)?).map_err(|_| L::get("ui.ded.no_lists"))
    }
    fn prepare(&self, folder: &Path, round: &Round) -> Result<String, String> {
        round.validate()?;
        let track = named_id(&self.json("/api/list/tracks")?, &round.track)
            .ok_or_else(|| L::get_args("ui.ded.unknown_track", &[round.track.clone().into()]))?;
        let class = named_id(&self.json("/api/list/vehicle_classes")?, &round.class)
            .ok_or_else(|| L::get_args("ui.ded.unknown_class", &[round.class.clone().into()]))?;
        let attrs = round.attributes(track, class);
        save_config(&folder.join("server.cfg"), &attrs)?;
        let state = self
            .json("/api/session/status")
            .ok()
            .and_then(|v| v["response"]["state"].as_str().map(str::to_owned));
        if state.is_some_and(|s| s != "Idle") {
            let params = attrs
                .iter()
                .map(|(key, value)| format!("session_{key}={value}"))
                .collect::<Vec<_>>()
                .join("&");
            if self
                .get(&format!("/api/session/set_next_attributes?{params}"))
                .is_ok()
            {
                // In a race the server may accept the next lobby while refusing a change to the current one.
                let _ = self.get(&format!(
                    "/api/session/set_attributes?copy_to_next=true&{params}"
                ));
                let check = || {
                    fs::read(folder.join("lua_output/pitcrew/state.json"))
                        .ok()
                        .and_then(|bytes| serde_json::from_slice::<Value>(&bytes).ok())
                        .and_then(|v| v["next_attributes"]["TrackId"].as_i64())
                };
                if check().is_none() {
                    return Ok(round.ready());
                }
                for _ in 0..8 {
                    if check() == Some(i64::from(track)) {
                        return Ok(round.ready());
                    }
                    std::thread::sleep(Duration::from_secs(1));
                }
            }
        }
        restart(folder).map(|_| round.ready())
    }
}
#[cfg(not(windows))]
fn restart(_: &Path) -> Result<String, String> {
    Err(L::get("ui.ded.restart_yourself"))
}

#[cfg(windows)]
fn restart(folder: &Path) -> Result<String, String> {
    use std::os::windows::process::CommandExt;
    use std::process::Command;
    // The local PitCrew DS agent can restart an elevated dedicated server.
    let agent = std::env::var_os("PROGRAMDATA")
        .map(PathBuf::from)
        .and_then(|p| fs::read(p.join("PitCrew/ds-agent/config.json")).ok())
        .and_then(|b| serde_json::from_slice::<Value>(&b).ok());
    if let Some(cfg) = agent {
        if let (Some(token), Some(port)) = (
            cfg["token"].as_str().filter(|s| !s.is_empty()),
            u16::try_from(cfg["port"].as_u64().unwrap_or(9001)).ok(),
        ) {
            let url = format!("http://127.0.0.1:{port}/restart");
            let client = ureq::AgentBuilder::new()
                .redirects(0)
                .timeout(Duration::from_secs(45))
                .build();
            if client
                .post(&url)
                .set("X-PitCrew-Token", token)
                .call()
                .is_ok()
            {
                return Ok(L::get("ui.ded.restarted"));
            }
        }
    }
    let exe = folder.join("DedicatedServerCmd.exe");
    if !exe.is_file() {
        return Err(L::get_args(
            "ui.ded.no_exe",
            &[folder.display().to_string().into()],
        ));
    }
    // An administrator may have other installations. Stop only the instance belonging to this cfg.
    let status=Command::new("powershell.exe").creation_flags(0x08000000).args(["-NoProfile","-NonInteractive","-Command",
        "$ErrorActionPreference='Stop'; Get-Process -Name DedicatedServerCmd -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $env:PITCREW_DS_PROGRAM } | ForEach-Object { $_.Kill(); if (-not $_.WaitForExit(5000)) {throw 'timeout'} }"])
        .env("PITCREW_DS_PROGRAM",&exe).status().map_err(|_|L::get("ui.ded.restart_failed"))?;
    if !status.success() {
        return Err(L::get("ui.ded.restart_yourself"));
    }
    Command::new(exe)
        .current_dir(folder)
        .creation_flags(0x08000000)
        .spawn()
        .map_err(|_| L::get("ui.ded.restart_failed"))?;
    Ok(L::get("ui.ded.restarted"))
}
pub(super) struct Dedicated {
    address: String,
    user: String,
    password: String,
    folder: Option<PathBuf>,
    running: Option<mpsc::Receiver<Result<String, String>>>,
    status: String,
}
impl Default for Dedicated {
    fn default() -> Self {
        Self {
            address: "127.0.0.1:9000".into(),
            user: String::new(),
            password: String::new(),
            folder: None,
            running: None,
            status: String::new(),
        }
    }
}
impl Dedicated {
    /// The dedicated-server box under the calendar (C# ChampServer*): address, administrator, Connect, then
    /// "Set up a single session" for the round that is next. The Rust build also lets you pick the server's folder.
    pub fn ui(&mut self, ui: &mut egui::Ui, round: Option<Round>) {
        if let Some(job) = &self.running {
            match job.try_recv() {
                Ok(Ok(s) | Err(s)) => {
                    self.status = s;
                    self.running = None;
                }
                Err(mpsc::TryRecvError::Disconnected) => {
                    self.status = L::get("ui.ded.session_failed");
                    self.running = None;
                }
                Err(mpsc::TryRecvError::Empty) => {
                    ui.ctx().request_repaint_after(Duration::from_millis(150));
                }
            }
        }
        look::card(look::white(0x08), 6, 8, 8).show(ui, |ui| {
            ui.set_width(ui.available_width());
            look::bold(ui, L::get("x.set_up_a_session_on_the_dedicated_server"), 11., look::TEAL);
            ui.add_space(2.);
            look::label(ui, L::get("x.note_here_you_race_against_the_game_s_st"), 10., look::YELLOW);
            ui.add_space(6.);
            let idle = self.running.is_none();
            let mut ping = false;
            ui.add_enabled_ui(idle, |ui| {
                ui.horizontal_wrapped(|ui| {
                    ui.spacing_mut().item_spacing.x = 6.;
                    look::text_box(ui, &mut self.address, 118.)
                        .on_hover_text(L::get("x.address_and_port_of_dedicatedservercmd"));
                    look::text_box(ui, &mut self.user, 82.)
                        .on_hover_text(L::get("x.administrator_name_from_server_cfg_may_b"));
                    ui.add(
                        egui::TextEdit::singleline(&mut self.password)
                            .password(true)
                            .id(crate::desktop::vr_password_id(ui))
                            .desired_width(82.)
                            .font(egui::FontId::proportional(11.)),
                    )
                    .on_hover_text(L::get("x.administrator_password_from_server_cfg_m"));
                    ping = look::button(ui, L::get("x.connect"), 11., look::white(0x18), look::white(0xA0), (10., 4.), true)
                        .clicked();
                    if look::button(ui, L::get("ui.linux.choose_folder"), 11., look::white(0x18), look::white(0xA0), (10., 4.), true)
                        .clicked()
                    {
                        if let Some(p) = rfd::FileDialog::new().pick_folder() {
                            self.folder = Some(p);
                        }
                    }
                });
            });
            if let Some(p) = &self.folder {
                look::label(ui, p.display().to_string(), 10., look::white(0x80));
            }
            ui.add_space(6.);
            let prepare = look::button(
                ui,
                L::get("x.set_up_a_single_session"),
                11.,
                look::alpha(look::RED, 0x30),
                egui::Color32::WHITE,
                (10., 5.),
                idle && round.is_some(),
            )
            .clicked();
            if ping || prepare {
                let failed = if ping { "ui.champ.connect_failed" } else { "ui.champ.prepare_failed" };
                // Report an empty round before looking for the installation or contacting the server.
                let pending = if ping {
                    Ok(L::get("ui.champ.connecting"))
                } else {
                    round.as_ref().ok_or_else(|| L::get("ui.champ.calendar_empty")).and_then(|r| {
                        r.validate().map(|_| L::get_args("ui.champ.preparing", &[r.number.into()]))
                    })
                };
                match pending.and_then(|status| {
                    self.status = status;
                    Client::new(&self.address, &self.user, &self.password)
                        .map_err(|e| L::get_args(failed, &[e.into()]))
                }) {
                    Err(e) => self.status = e,
                    Ok(client) => {
                        let selected = self.folder.clone();
                        let (tx, rx) = mpsc::sync_channel(1);
                        self.running = Some(rx);
                        std::thread::spawn(move || {
                            let result = if ping {
                                client.get("/api/version").map(|_| L::get("ui.ded.found"))
                            } else {
                                let install = selected.or_else(|| {
                                    steam_library::game_folders(
                                        "steamapps/common/Automobilista 2 - Dedicated Server",
                                    )
                                    .into_iter()
                                    .find(|p| p.join("DedicatedServerCmd.exe").is_file())
                                });
                                match (install, round) {
                                    (Some(p), Some(round)) => client.prepare(&p, &round),
                                    _ => Err(L::get("ui.ded.not_installed")),
                                }
                            };
                            let _ = tx.send(result.map_err(|e| L::get_args(failed, &[e.into()])));
                        });
                    }
                }
            }
            ui.add_space(6.);
            if self.running.is_some() {
                ui.horizontal_wrapped(|ui| {
                    ui.spinner();
                    look::label(ui, self.status.clone(), 10., look::white(0xA0));
                });
            } else {
                let status = if self.status.is_empty() { L::get("x.not_connected_yet") } else { self.status.clone() };
                look::label(ui, status, 10., look::white(0x80));
            }
        });
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn setup_keeps_unrelated_settings_and_scopes_round_locks_to_the_session() {
        let input="// admin\r\nname : Test\r\nsessionAttributes : {\r\n    \"Custom\" : \"x,y\",\r\n    \"VehicleModelId\" : 12,\r\n    \"TrackId\" : 1,\r\n}\r\nother : {}\r\n";
        let round = Round {
            number: 2,
            display: "Spa".into(),
            track: "Spa".into(),
            class: "GT".into(),
            drivers: 99,
            laps: 7,
            practice: 15,
            qualifying: 10,
            difficulty: 100,
        };
        let updated = update_config(input, &round.attributes(-27, 93)).unwrap();
        assert!(updated.starts_with("// admin\r\nname : Test\r\nsessionAttributes"));
        assert!(updated.ends_with("other : {}\r\n"));
        assert!(updated.contains("\"TrackId\" : -27,"));
        assert!(updated.contains("\"GridSize\" : 32,"));
        assert!(updated.contains("\"Custom\" : \"x,y\","));
        assert!(!updated.contains("VehicleModelId"));
        assert!(update_config("sessionAttributes : {\n", &round.attributes(1, 2)).is_err());
    }
    #[test]
    fn prepares_next_lobby_using_the_ids_reported_by_the_server() {
        let server = crate::profile_sync::test_server::TestServer::start();
        let client = Client::new(
            server.url().trim_start_matches("http://"),
            "driver",
            "fixture",
        )
        .unwrap();
        let path = tempfile::tempdir().unwrap();
        fs::write(path.path().join("server.cfg"), "sessionAttributes : {\n}\n").unwrap();
        for response in [
            r#"{"response":[{"name":"Spa","id":-3}]}"#,
            r#"[{"name":"GT","value":12}]"#,
            r#"{"response":{"state":"Running"}}"#,
            "{}",
            "{}",
        ] {
            server.push(200, response);
        }
        let round = Round {
            number: 2,
            display: "Spa".into(),
            track: "SPA".into(),
            class: "gt".into(),
            drivers: 12,
            laps: 5,
            practice: 15,
            qualifying: 10,
            difficulty: 70,
        };
        let empty = Round { track: " ".into(), ..round.clone() };
        assert_eq!(client.prepare(path.path(), &empty), Err(L::get_args("ui.champ.round_no_circuit", &[2.into()])));
        let ready = client.prepare(path.path(), &round).unwrap();
        assert_eq!(ready, L::get_args("ui.champ.round_ready", &[2.into(), "Spa".into(), "gt".into()]));
        let requests = server.take();
        assert_eq!(requests.len(), 5);
        assert!(requests[3]
            .target
            .starts_with("/api/session/set_next_attributes?"));
        assert!(requests[3].target.contains("session_TrackId=-3"));
        assert_eq!(
            requests[0].header("Authorization"),
            Some("Basic ZHJpdmVyOmZpeHR1cmU=")
        );
    }
}
