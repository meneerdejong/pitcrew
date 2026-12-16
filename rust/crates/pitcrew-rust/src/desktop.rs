use crate::drive::Drive;
use crate::live::{LiveStatus, LiveTelemetry, POLL_INTERVAL};
use crate::paint::PaintPage;
use crate::modes::{ModeChoice, ModeSnapshot};
use crate::resources;
use crate::sessions::{Page, Sessions};
use eframe::egui::{self, Color32, RichText};
use pitcrew_core::models::TelemetryData;
use pitcrew_services::audio::{find_voices, Speech};
use pitcrew_services::phrases::{ResponseManager, L};
use pitcrew_services::storage::LocalTelemetryStore;
use std::fs::{File, OpenOptions};
use std::path::PathBuf;
use std::sync::{mpsc, Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant};

const RED: Color32 = Color32::from_rgb(230, 57, 70);
const NAVY: Color32 = Color32::from_rgb(16, 16, 20);

#[derive(Clone, Default)]
struct Gauges {
    lap_distance: f32,
    track_variation: String,
    gear: i32,
    rpm: f32,
    throttle: f32,
    brake: f32,
    fuel: fuel::Fuel,
    rpm_ratio: f32,
    tyre_zones: [[f32; 4]; 3],
    tyre_temp: [f32; 4],
    brake_temp: [f32; 4],
    position: i32,
    participants: i32,
    session: pitcrew_core::models::SessionState,
    gap_ahead: Option<f32>,
    gap_behind: Option<f32>,
    slip: Option<f32>,
}
impl Gauges {
    fn from_frame(f: &TelemetryData, drive: &Drive<'_>) -> Self {
        Self {
            lap_distance: f.lap_distance,
            track_variation: f.track_variation.clone(),
            gear: f.gear,
            rpm: f.rpm,
            throttle: f.throttle,
            brake: f.brake,
            fuel: fuel::Fuel::new(Drive::fuel_litres(f), drive.fuel_model()),
            rpm_ratio: if f.max_rpm > 0.0 {
                (f.rpm / f.max_rpm).clamp(0.0, 1.0)
            } else {
                0.0
            },
            tyre_zones: [f.tyre_temp_left, f.tyre_temp_center, f.tyre_temp_right],
            tyre_temp: f.tyre_temp,
            brake_temp: f.brake_temp,
            position: f.position,
            participants: f.num_participants,
            session: f.session_state,
            gap_ahead: (f.split_time_ahead.is_finite() && f.split_time_ahead > 0.0).then_some(f.split_time_ahead),
            gap_behind: (f.split_time_behind.is_finite() && f.split_time_behind > 0.0).then_some(f.split_time_behind),
            slip: instruments::slip_angle(f.local_velocity),
        }
    }
}

fn push_hud_line(lines: &mut Arc<std::collections::VecDeque<(String, String)>>, line: (String, String)) {
    let history = Arc::make_mut(lines);
    if history.len() >= 200 {
        history.pop_front();
    }
    history.push_back(line);
}

#[derive(Clone, Default)]
struct Snapshot {
    focus:(bool,usize),
    jack_evidence:Option<Arc<pitcrew_services::engine::jack_evidence::Card>>,
    broadcast:crate::broadcast::View,
    brake_trainer: bool,
    brake_meter: Option<pitcrew_core::coaching::BrakeMeterState>,
    measurement:Option<Arc<crate::measurements::Sample>>,
    live: LiveStatus,
    mode: ModeSnapshot,
    mode_error: Option<String>,
    garage:Option<Arc<pitcrew_core::setup::CarSetupProfile>>,
    gauges: Gauges,
    pedals: Vec<[f32; 2]>,
    session_id: i32,
    speech_since: Option<Instant>,
    delta: Option<f32>,
    delta_mode: pitcrew_core::timing::DeltaMode,
    engineering:Option<crate::engineering::Live>,
    championship_error: Option<String>,
    wake_driver:bool,
    messages: Arc<std::collections::VecDeque<(String, String)>>,
}

// The worker owns the game readers, SQLite recorder and coaches. Rendering can be
// suspended or resized without pausing telemetry or building up a queue of frames.
enum WorkerCommand {
    RadioProvider(Arc<pitcrew_services::ai::AiChatService>,Arc<pitcrew_services::api::PitCrewApiClient>),
    Social(Vec<String>),
    Notice(String),
    ReplayViewing(bool),
    SelectGame(crate::live::selection::Selection),
    Garage(crate::garage::Edit),
    Coaches(crate::coach_controls::CoachControls),
    DirtPort(u16),
    Talk { query: String, language:String, session_id:i32, reply:mpsc::SyncSender<Option<(String,String)>> },
    Wake{query:String,language:String,session_id:i32,reply:mpsc::SyncSender<Option<(String,String)>>},
    Mode(ModeChoice),
    Stop,
    StopIfIdle(mpsc::SyncSender<bool>),
}

struct Worker {
    race_voice: crate::voice::race::Link,
    radio_initialized:bool,
    game_choice:crate::live::selection::Selection,
    diagnostics:debug::Diagnostics,
    garage_votes:crate::garage::community::Community,
    packs:crate::coach_management::packs::Active,
    experiment:crate::experiments::Link,
    carlo:crate::engineering::Link,
    championship_starts:mpsc::Receiver<(String,i32)>,
    reference: crate::reference::Link,
    snapshot: Arc<Mutex<Snapshot>>,
    stop: mpsc::Sender<WorkerCommand>,
    handle: Option<thread::JoinHandle<()>>,
}
impl Worker {
    fn start(
        store: Arc<LocalTelemetryStore>,
        responses: Arc<ResponseManager>,
        speech: Option<Arc<Speech>>,
        profile: PathBuf,
        mut mode: ModeChoice,
    ) -> Self {
        let snapshot = Arc::new(Mutex::new(Snapshot::default()));
        let target = snapshot.clone();
        let game_choice=crate::live::selection::Selection::load(&store);
        let diagnostics=debug::Diagnostics::new(&profile,&store);let diagnostic_tap=diagnostics.tap();
        let garage_votes=crate::garage::community::Community::new(&profile);let votes=garage_votes.clone();
        let carlo=crate::engineering::link(&store);let settings=carlo.clone();
        let experiment=crate::experiments::State::open(store.clone());
        let week=experiment.clone();
        let packs=crate::coach_management::packs::active(&profile,&store,&responses);
        let drive_packs=packs.clone();
        let reference=crate::reference::link(&store);
        let selected=reference.clone();
        let (stop, rx) = mpsc::channel();
        let race_voice=crate::voice::race::Link::default();
        let radio_link=race_voice.clone();
        let (race_started,championship_starts) = mpsc::sync_channel(4);
        let handle = thread::spawn(move || {
            let mut race_voice=crate::voice::race::Detection::default();
            let mut ai_radio:Option<radio_ai::RadioAi>=None;
            let mut reader = LiveTelemetry::new();
            let mut waiting = crate::integrations::waiting::Hints::default();
            reader.select(game_choice);
            let mut coaches=crate::coach_controls::CoachControls::load(&store);
            let screenshots=Arc::new(crate::game_window::Screens::new(&profile));
            let garage_root=profile.clone();
            let mut garage:Option<Arc<pitcrew_core::setup::CarSetupProfile>>=None;
            let mut next_garage=Instant::now();
            let mut championship = crate::championship::RaceCapture::for_profile(profile);
            let mut capture_error = None;
            let mut mode_error = None;
            let mut game = None;
            let mut drive: Option<Drive> = None;
            let mut preview: Option<(pitcrew_services::audio::CueOutput,Instant)> = None;
            let mut gauges = Gauges::default();
            let mut messages=Arc::new(std::collections::VecDeque::new());
            let mut previous_coach=None;
            let mut speech_since = Instant::now();
            let mut previous_session = 0;
            let mut pedals = std::collections::VecDeque::with_capacity(100);
            loop {
                let started = Instant::now();
                if preview.as_ref().is_some_and(|(_,last)| last.elapsed()>Duration::from_secs(2)) {
                    preview = None;
                }
                let frame = reader.poll();
                if reader.game() != game {
                    speech_since = started;
                    let finished = if let Some(mut old) = drive.take() {
                        old.finish();
                        old.take_mode_messages()
                    } else { Vec::new() };
                    capture_error = championship.stop().err();
                    pedals.clear();
                    messages=Arc::new(Default::default());
                    previous_coach=None;
                    game = reader.game();
                    if game.is_none() {
                        for line in finished {
                            push_hud_line(&mut messages, ("PitCrew".into(), line));
                        }
                    }
                    drive = game.map(|name| match &speech {
                        Some(speaker) => {
                            Drive::with_speech(name, &store, responses.clone(), speaker.clone())
                        }
                        None => Drive::new(name, &store, responses.clone()),
                    });
                    if let (Some(ai), Some(d))=(&ai_radio,&mut drive){ai.connect_vision(d,screenshots.clone());}
                    garage=None;
                    if let Some(d)=&mut drive {d.engineering.controls=settings.clone();d.experiment=Some(week.clone());d.configure_garage(&garage_root);d.engine_mut().setup_capabilities=Some(Box::new(votes.clone()));d.set_coaches(&coaches);d.engine_mut().set_language_pack_manager(drive_packs.clone());}
                    gauges = Gauges::default();
                }
                if let Some(hint) = waiting.tick(started, reader.waiting_game(),
                    drive.as_ref().is_some_and(|d| d.engine().replay_viewing_override()), || reader.udp_error()) {
                    push_hud_line(&mut messages, ("PitCrew".into(), hint));
                }
                if let (Some(d), Some(f)) = (&mut drive, &frame) {
                    d.reference_choice=selected.lock().unwrap_or_else(std::sync::PoisonError::into_inner).clone();
                    mode_error = d.tick_with_mode(f, &reader.mode_input(), mode).err();
                    if let Some(name) = game {
                        let result = if d.session_id() == 0 { championship.stop() } else if d.recordable_frame() { championship.frame(name, d.session_id(), f) } else { Ok(()) };
                        if let Some(start)=championship.take_start(){let _=race_started.try_send(start);}
                        if let Err(error) = result {
                            capture_error = Some(error);
                        }
                    }
                    gauges = Gauges::from_frame(f, d);
                    if pedals.len() == 100 {
                        pedals.pop_front();
                    }
                    pedals.push_back([gauges.throttle, gauges.brake]);
                }
                race_voice.tick(&radio_link,game,drive.as_ref().map_or(0,Drive::session_id),frame.as_ref(),
                    drive.as_ref().is_some_and(|d| d.recordable_frame() && !d.engine().replay_viewing_override()));
                if let Some(d) = drive.as_mut() {
                    for line in d.take_mode_messages() {
                        push_hud_line(&mut messages, ("PitCrew".into(), line));
                    }
                    if frame.is_none() { d.engine_mut().check_replay_feed(); }
                }
                if let Some((who,line,reply))=ai_radio.as_mut().and_then(|ai|ai.poll(drive.as_ref().map_or(0,Drive::session_id))){
                    let spoken=if let Some(d)=drive.as_mut(){d.ai_reply(&who,&line)}
                    else{
                        use pitcrew_services::engine::stand_ins::TtsService;
                        if let Some(s)=&speech{s.speak_line(&line,&who,Some(3.),"radio");}
                        push_hud_line(&mut messages, (who.clone(), line.clone()));
                        true
                    };
                    if let Some(reply)=reply{let _=reply.send(spoken.then_some((who,line)));}
                }
                let message=drive.as_ref().and_then(Drive::latest_message);
                if let Some(new)=message.as_ref().filter(|v| previous_coach.as_ref()!=Some(*v)) {
                    previous_coach=Some(new.clone());
                    push_hud_line(&mut messages, new.clone());
                }
                if started>=next_garage {
                    if let (Some(ai), Some(d))=(&ai_radio,&mut drive){ai.configure_calm(d.engine_mut());}
                    let current=drive.as_ref().and_then(Drive::garage_car);
                    if current!=garage.as_deref() { garage=current.cloned().map(Arc::new); }
                    next_garage=started+Duration::from_secs(1);
                }
                diagnostic_tap.tick(frame.as_ref(),game,||debug::sample(&store,speech.as_ref(),reader.status().connected,drive.as_ref().map_or(0,Drive::session_id),message.as_ref()));
                let session_id = drive.as_ref().map_or(0, Drive::session_id);
                if session_id != previous_session {
                    speech_since = started;
                    previous_session = session_id;
                }
                let view = Snapshot {
                    focus:drive.as_ref().map(Drive::first_ride_focus).unwrap_or_default(),
                    jack_evidence:drive.as_ref().and_then(Drive::jack_evidence),
                    garage:garage.clone(),
                    measurement:reader.measurement.clone(),
                    live: reader.status().clone(),
                    mode: drive.as_ref().map(Drive::mode_snapshot).unwrap_or_else(|| ModeSnapshot::idle(mode)),
                    mode_error: mode_error.clone(),
                    gauges: gauges.clone(),
                    pedals: pedals.iter().copied().collect(),
                    session_id,
                    speech_since: Some(speech_since),
                    wake_driver:drive.as_ref().is_some_and(|d| d.recordable_frame() && !d.engine().replay_viewing_override()) && reader.status().frame.is_some(),
                    delta: drive.as_ref().and_then(Drive::delta),
                    delta_mode:drive.as_ref().map(Drive::effective_delta_mode).unwrap_or_else(||selected.lock().unwrap_or_else(std::sync::PoisonError::into_inner).mode()),
                    championship_error: capture_error.clone(),
                    engineering:drive.as_ref().filter(|d|d.session_id()>0).map(|d|d.engineering.live.clone()),
                    messages: messages.clone(),
                    broadcast:drive.as_mut().map(|d| d.broadcast_view(coaches.spotter_glow && reader.status().frame.is_some())).unwrap_or_default(),
                    brake_trainer: coaches.brake_trainer,
                    brake_meter:drive.as_ref().filter(|_|coaches.brake_trainer && reader.status().frame.is_some()).and_then(Drive::brake_meter),
                };
                *target
                    .lock()
                    .unwrap_or_else(std::sync::PoisonError::into_inner) = view;
                match rx.recv_timeout(POLL_INTERVAL.saturating_sub(started.elapsed())) {
                    Err(mpsc::RecvTimeoutError::Timeout) => (),
                    Ok(WorkerCommand::Notice(line)) => push_hud_line(&mut messages, ("PitCrew".into(), line)),
                    Ok(WorkerCommand::Social(lines))=>{
                        for line in lines {
                            push_hud_line(&mut messages, (L::get("x.community"), line));
                        }
                    }
                    Ok(WorkerCommand::ReplayViewing(on))=>{if let Some(d)=drive.as_mut(){d.engine_mut().set_replay_viewing(on);}}
                    Ok(WorkerCommand::Mode(choice)) => {
                        mode = choice;
                        let notice = ModeSnapshot::switched(choice, reader.mode_input().automatic);
                        push_hud_line(&mut messages, ("PitCrew".into(), notice));
                    }
                    Ok(WorkerCommand::Coaches(next)) => {
                        let listen = next.beeps() && coaches.beep_volume != next.beep_volume;
                        coaches = next;
                        if let Some(d) = &mut drive {
                            d.set_coaches(&coaches);
                            if listen { d.preview_brake_beep(); }
                        } else if let Some(speech) = speech.as_ref().filter(|_| listen) {
                            // The user can set the volume before starting a simulator.
                            let (cue, last) = preview.get_or_insert_with(||
                                (pitcrew_services::audio::CueOutput::new(speech.clone()), Instant::now()));
                            *last = Instant::now();
                            cue.set_brake_beep_volume(coaches.beep_volume as f32 / 100.);
                            cue.preview_brake_beep();
                        }
                    }
                    Ok(WorkerCommand::Garage(edit))=>{ if let Some(d)=&mut drive {d.garage_edit(edit);} },
                    Ok(WorkerCommand::SelectGame(choice))=>reader.select(choice),
                    Ok(WorkerCommand::DirtPort(port)) => reader.set_dirt_port(port),
                    Ok(WorkerCommand::RadioProvider(service,api))=>{
                        let connected=radio_ai::RadioAi::new(service,api,store.clone());
                        if let Some(d)=drive.as_mut(){connected.connect_vision(d,screenshots.clone());}
                        ai_radio=Some(connected);
                    }
                    Ok(WorkerCommand::Wake{query,language,session_id,reply})=>{
                        if drive.as_ref().is_some_and(|d| d.session_id()==session_id && session_id>0 && d.recordable_frame() && !d.engine().replay_viewing_override()) {
                            if let Some(ai)=ai_radio.as_mut(){ai.question(drive.as_mut(),query,language,session_id,Some(reply));}
                            else if let Some(d)=drive.as_mut(){let _=reply.send(d.driver_request(&query,&language));}
                        }
                    }
                    Ok(WorkerCommand::Talk{query,language,session_id,reply})=>{
                        if let Some(ai)=ai_radio.as_mut(){ai.question(drive.as_mut(),query,language,session_id,Some(reply));}
                        else{
                            let response=drive.as_mut().filter(|d|d.session_id()==session_id).and_then(|d|d.driver_request(&query,&language));
                            let _=reply.send(response);
                        }
                    }
                    Ok(WorkerCommand::StopIfIdle(reply)) => {
                        let idle = drive.as_ref().is_none_or(|d| d.session_id() == 0);
                        let _ = reply.send(idle);
                        if idle {
                            break;
                        }
                    }
                    Ok(WorkerCommand::Stop) | Err(mpsc::RecvTimeoutError::Disconnected) => break,
                }
            }
            if let Some(mut d) = drive {
                d.finish();
            }
            if let Err(error) = championship.stop() {
                pitcrew_services::logging::AppLog::sync().append(&format!("{error}\n"));
            }
            reader.stop();
        });
        Self {
            race_voice,
            radio_initialized:false,
            game_choice,
            diagnostics,
            packs,
            carlo,
            championship_starts,
            experiment,
            garage_votes,
            reference,
            snapshot,
            stop,
            handle: Some(handle),
        }
    }
}
impl Worker {
    fn stop_if_idle(&mut self) -> bool {
        let (reply, result) = mpsc::sync_channel(1);
        let idle = self.stop.send(WorkerCommand::StopIfIdle(reply)).is_err()
            || result.recv().unwrap_or(true);
        if idle {
            if let Some(handle) = self.handle.take() {
                let _ = handle.join();
            }
        }
        idle
    }
}
impl Drop for Worker {
    fn drop(&mut self) {
        self.garage_votes.bind(None);
        let _ = self.stop.send(WorkerCommand::Stop);
        if let Some(handle) = self.handle.take() {
            let _ = handle.join();
        }
    }
}

// The desktop and the OpenVR rasterizer share the OS fallback fonts for
// Japanese and Korean. Load each font only once, outside the telemetry loop.
fn fallback_fonts() -> &'static [(String, Vec<u8>)] {
    static FONTS: std::sync::LazyLock<Vec<(String, Vec<u8>)>> = std::sync::LazyLock::new(|| {
        let mut paths = Vec::new();
        if let Some(windows) = std::env::var_os("WINDIR") {
            for name in ["YuGothM.ttc", "meiryo.ttc", "malgun.ttf", "seguisym.ttf", "seguiemj.ttf"] {
                paths.push(PathBuf::from(&windows).join("Fonts").join(name));
            }
        } else {
            for name in [
                "/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc",
                "/usr/share/fonts/truetype/droid/DroidSansFallbackFull.ttf",
                "/usr/share/fonts/truetype/noto/NotoSansSymbols2-Regular.ttf",
                "/usr/share/fonts/truetype/noto/NotoSansSymbols-Regular.ttf",
            ] {
                paths.push(PathBuf::from(name));
            }
        }
        paths.into_iter().filter_map(|path| {
            let bytes = std::fs::read(&path).ok()?;
            Some((path.to_string_lossy().to_string(), bytes))
        }).collect()
    });
    &FONTS
}

fn install_fonts(ctx: &egui::Context) {
    let mut fonts = egui::FontDefinitions::default();
    for (name, bytes) in fallback_fonts() {
        fonts
            .font_data
            .insert(name.clone(), Arc::new(egui::FontData::from_static(bytes)));
        for family in [egui::FontFamily::Proportional, egui::FontFamily::Monospace] {
            fonts.families.entry(family).or_default().push(name.clone());
        }
    }
    ctx.set_fonts(fonts);
}

use dash::DashTab;
use settings::SettingsPage;

struct Desktop {
    first_ride:first_ride::FirstRide,
    scale:scale::Scale,
    last_scale:Option<scale::Scale>,
    /// The layout the window was last sized for, and the height the open settings page wants (unscaled).
    shell:Option<window::Plan>,
    settings_wants:f32,
    updates:crate::updates::Updates,
    broadcast:crate::broadcast::Panel,
    ducker:crate::broadcast::Ducker,
    retention:retention::Retention,
    sound:crate::sound::Sound,
    hotkeys:hotkeys::Hotkeys,
    management:crate::coach_management::Management,
    experiment:crate::experiments::Page,
    reports:crate::reports::Reports,
    garage:crate::garage::Garage,
    car_drawing:car_picture::Drawing,
    references:crate::reference::Picker,
    overlays: overlays::Overlays,
    worker: Worker,
    mode: ModeChoice,
    account: crate::account::Account,
    radio: radio::Radio,
    wake:wake::Wake,
    voice: crate::voice::Voice,
    voice_lab: crate::voice_lab::VoiceLab,
    community: crate::community::Community,
    profile: Option<i32>,
    store: Arc<LocalTelemetryStore>,
    settings_page: SettingsPage,
    coaches:crate::coach_controls::CoachControls,
    integrations:crate::integrations::Integrations,
    ai: crate::ai_panel::AiPanel,
    sessions: Sessions,
    root: PathBuf,
    speech: Option<Arc<Speech>>,
    muted: bool,
    topmost: bool,
    responses: Arc<ResponseManager>,
    _lock: File,
    previous_session: i32,
    dash: DashTab,
    dashboard: bool,
    mini: bool,
    paint: PaintPage,
    championship: crate::championship::ChampionshipPage,
    settings: bool,
    error: Option<String>,
}

pub(crate) fn profile_root(root: &std::path::Path, user_id: Option<i32>) -> PathBuf {
    user_id.map_or_else(
        || root.to_path_buf(),
        |id| root.join("Users").join(id.to_string()),
    )
}
impl Desktop {
    fn open(
        cc: &eframe::CreationContext<'_>,
        root: PathBuf,
    ) -> Result<Self, Box<dyn std::error::Error + Send + Sync>> {
        std::fs::create_dir_all(&root)?;
        let lock = OpenOptions::new()
            .create(true)
            .truncate(false)
            .write(true)
            .read(true)
            .open(root.join("desktop.lock"))?;
        lock.try_lock()
            .map_err(|e| format!("{} ({}): {e}", crate::NAME, root.display()))?;
        let responses = resources::initialize_text(&root)?;
        install_fonts(&cc.egui_ctx);
        let mut visuals = egui::Visuals::dark();
        visuals.panel_fill = NAVY;
        visuals.selection.bg_fill = Color32::from_rgb(117, 36, 44);
        cc.egui_ctx.set_visuals(visuals);
        let account = crate::account::Account::load(&root);
        let store = crate::account::store_for(&root, &account.api)?;
        let coaches=crate::coach_controls::CoachControls::load(&store);
        let (speech,voice_error)=match find_voices().map(|dir| Speech::open(&dir,&L::lang())).transpose(){
            Ok(speech)=>(speech,None),
            Err(error)=>(None,Some(error))
        };
        let speech=speech.or_else(||Speech::without_local(&L::lang()).ok());
        let muted = std::fs::read_to_string(root.join("mute")).unwrap_or_default() == "1";
        if let Some(speaker) = &speech {
            speaker.set_muted(muted);
        }
        let folder = profile_root(&root, account.api.user_id());
        let sound=crate::sound::Sound::load(&folder);
        let management=crate::coach_management::Management::new(folder.clone(),&store,&responses);
        let ai = crate::ai_panel::AiPanel::new(folder.clone(),speech.clone());
        crate::coach_management::prompt::apply(&store,&ai.service,&L::lang());
        let sessions=Sessions::new(store.clone(),ai.service.clone(),account.api.clone());
        let paint=PaintPage::for_profile(folder.clone(), account.api.is_logged_in());
        let championship = crate::championship::ChampionshipPage::for_profile(folder.clone());
        let mode = std::fs::read(root.join("hud-mode.json")).ok().and_then(|b|serde_json::from_slice(&b).ok()).unwrap_or_default();
        Ok(Self {
            first_ride:first_ride::FirstRide::load(&store),
            scale:scale::Scale::load(&store),last_scale:None,shell:None,settings_wants:window::SETTINGS,
            updates:crate::updates::Updates::new(&root),
            broadcast:Default::default(),
            ducker:crate::broadcast::Ducker::new(&root),
            sound,
            management,
            experiment:Default::default(),
            reports:crate::reports::Reports::load(),
            garage:Default::default(),
            car_drawing:Default::default(),
            references:Default::default(),
            overlays: overlays::Overlays::load(&root),
            mode,
            worker: Worker::start(store.clone(), responses.clone(), speech.clone(), folder, mode),
            profile: account.api.user_id(),
            account,
            hotkeys:hotkeys::Hotkeys::load(&store, speech.clone()),
            wake:wake::Wake::load(&store),
            retention:Default::default(),
            radio: Default::default(),
            voice: Default::default(),
            voice_lab: Default::default(),
            community: Default::default(),
            store,
            settings_page: SettingsPage::General,
            coaches,
            integrations:Default::default(),
            ai,
            speech,
            muted,
            topmost: read_topmost(&root),
            sessions,
            root,
            responses,
            _lock: lock,
            previous_session: 0,
            dash: DashTab::Overview,
            dashboard: false,
            mini: false,
            paint,
            championship,
            settings: false,
            error: voice_error,
        })
    }

    fn profile_changed(&mut self, recording: i32) {
        self.account.recording=recording>0;
        self.account.poll();
        let changing=self.account.delete_requested() || self.account.delete_paused_worker() || self.account.pending.is_some() || self.account.api.user_id()!=self.profile;
        if !self.account.corner_reports.hold(changing) { return; }
        if !self.retention.tick(changing,&self.store,profile_root(&self.root,self.profile),&self.worker.snapshot){return;}
        if !self.management.tick(&self.store,&self.responses,&self.worker.packs,changing){return;}
        if changing && (!self.sessions.betting.suspend() || !self.championship.suspend_online()){return;}
        if !changing{
            self.management.refresh_lines(&self.root, &self.responses, &self.account.api);
            self.account.tick_auto_upload(&self.store,recording);
            for start in self.worker.championship_starts.try_iter(){self.championship.race_started(start);}
            let state=self.worker.snapshot.clone();
            self.championship.tick_online(&self.account.api,move||state.lock().unwrap_or_else(std::sync::PoisonError::into_inner).session_id>0);
        }
        if self.account.delete_requested(){
            let idle=recording==0 && self.worker.stop_if_idle();
            self.account.start_delete(idle);
            if idle && !self.account.delete_paused_worker(){
                self.worker=Worker::start(self.store.clone(),self.responses.clone(),self.speech.clone(),profile_root(&self.root,self.profile),self.mode);
            }
        }
        if self.account.resume_after_delete_failure(){
            self.worker=Worker::start(self.store.clone(),self.responses.clone(),self.speech.clone(),profile_root(&self.root,self.profile),self.mode);
        }
        if let Some((message,removed))=self.account.take_session_deletion(){
            if removed {self.sessions.refresh();}
            self.sessions.deletion_status=Some(message);
        }
        if self.account.take_cloud_changes() {
            self.sessions.refresh();
        }
        if self.account.pending.is_none() && self.account.api.user_id() != self.profile {
            self.account.pending = Some(self.account.api.clone());
        }
        if recording > 0 || !self.account.can_switch() {
            return;
        }
        let Some(next) = self.account.pending.clone() else {
            return;
        };
        let next_store = match crate::account::store_for(&self.root, &next) {
            Ok(store) => store,
            Err(error) => {
                self.account.status = Some(error);
                self.account.pending = None;
                return;
            }
        };
        let deleting=self.account.delete_paused_worker();
        // The displayed snapshot can be one tick old. The recorder itself acknowledges this switch.
        if !self.worker.stop_if_idle() {
            return;
        }
        if let Err(e) = crate::account::Account::persist(&self.root, &next) {
            self.account.status = Some(e.to_string());
            // The server has already accepted the deletion. Keep this worker stopped and
            // retry the credential handoff before removing the acknowledged profile.
            if deleting {return;}
            self.account.pending = None;
            self.worker = Worker::start(
                self.store.clone(),
                self.responses.clone(),
                self.speech.clone(),
                profile_root(&self.root, self.profile),
                self.mode,
            );
            return;
        }
        if deleting {self.store.dispose();}
        self.profile = next.user_id();
        self.community = Default::default();
        self.experiment=Default::default();
        self.radio = Default::default();
        let folder = profile_root(&self.root, self.profile);
        crate::paint::close_viewer();
        self.paint=PaintPage::for_profile(folder.clone(), next.is_logged_in());
        self.ai = crate::ai_panel::AiPanel::new(folder.clone(),self.speech.clone());
        self.championship = crate::championship::ChampionshipPage::for_profile(folder.clone());
        self.account.api = next;
        self.account.pending = None;
        self.store = next_store;
        crate::coach_management::prompt::apply(&self.store,&self.ai.service,&L::lang());
        self.first_ride=first_ride::FirstRide::load(&self.store);
        self.wake=wake::Wake::load(&self.store);
        self.hotkeys=hotkeys::Hotkeys::load(&self.store, self.speech.clone());
        self.sound=crate::sound::Sound::load(&folder);
        self.management=crate::coach_management::Management::new(folder.clone(),&self.store,&self.responses);
        self.coaches=crate::coach_controls::CoachControls::load(&self.store);
        self.scale=scale::Scale::load(&self.store);
        self.sessions = Sessions::new(self.store.clone(),self.ai.service.clone(),self.account.api.clone());
        self.account.status=self.account.changed_profile();
        self.worker = Worker::start(
            self.store.clone(),
            self.responses.clone(),
            self.speech.clone(),
            folder,
            self.mode,
        );
        self.garage=Default::default();
        self.car_drawing=Default::default();
        self.reports=Default::default();
        self.previous_session = 0;
    }

    /// The settings drawer: the tabs, then the page in a scroll area. Returns the height the page wants.
    fn settings(&mut self, ui: &mut egui::Ui) -> f32 {
        let top = ui.cursor().top();
        self.settings_tabs(ui);
        let tabs = ui.cursor().top() - top;
        let page = egui::ScrollArea::vertical()
            .id_salt(("settings-page", self.settings_page as u8))
            .auto_shrink([false, false])
            .show(ui, |ui| self.settings_page(ui));
        tabs + page.content_size.y + 20.
    }
    fn settings_page(&mut self, ui: &mut egui::Ui) {
        self.settings_tab(ui);
    }
}
mod fuel;
mod instruments;
mod cockpit;
mod brake_meter;
mod car_picture;
mod retention;
mod debug;
pub(crate) mod radio_ai;
mod drawers;
mod dash;
mod settings;
mod first_ride;
mod scale;
mod hotkeys;
mod radio;
mod wake;
mod overlays;
mod window;
impl Desktop {
    fn window_plan(&self, ctx: &egui::Context) -> window::Plan {
        let hud = self.scale.hud as f32 / 100.;
        let text = self.scale.text as f32 / 100.;
        window::plan(&window::Need {
            hud: cockpit::height(self.mini, self.coaches.brake_trainer) * hud,
            dashboard: self.dashboard.then_some(window::DASHBOARD * text),
            settings: self.settings.then_some((window::SETTINGS * text, self.settings_wants * text)),
            screen: ctx.input(|i| i.viewport().monitor_size).map(|m| m.y),
        })
    }
}
impl Drop for Desktop {
    fn drop(&mut self){ self.management.finish_edits(&self.store,&self.responses); }
}
/// Register masked editors so SteamVR uses its password keyboard only on these fields.
pub(crate) fn vr_password_id(ui:&egui::Ui)->egui::Id{
    let id=ui.next_auto_id().with("masked-editor");
    ui.ctx().data_mut(|d| d.insert_temp(id.with("vr-masked"),true));
    id
}

impl eframe::App for Desktop {
    fn raw_input_hook(&mut self,ctx:&egui::Context,raw:&mut egui::RawInput){
        self.overlays.raw(ctx,raw,self.account.api.user_id());
    }

    /// The window is see-through: only the HUD bar and the open drawers are painted (C# AllowsTransparency).
    fn clear_color(&self, _: &egui::Visuals) -> [f32; 4] {
        [0.; 4]
    }

    fn update(&mut self, ctx: &egui::Context, frame: &mut eframe::Frame) {
        let s = self
            .worker
            .snapshot
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
            .clone();
        if !self.dashboard || self.dash!=DashTab::Betting{ self.sessions.betting.hidden(); }
        if s.live.game.is_some() || self.account.api.user_id()!=self.profile || self.account.pending.is_some(){self.broadcast.stop();}
        let leaving_garage = !self.dashboard || self.dash!=DashTab::Carlo || ctx.input(|i|i.viewport().close_requested());
        for edit in self.garage.take_due(Instant::now(), leaving_garage) {
            let _=self.worker.stop.send(WorkerCommand::Garage(edit));
        }
        self.profile_changed(s.session_id);
        let idle = s.session_id == 0 && self.account.pending.is_none() && !self.account.delete_requested();
        for line in self.integrations.check_links(&self.root, idle) {
            let _ = self.worker.stop.send(WorkerCommand::Notice(line));
        }
        if !self.worker.radio_initialized && self.account.pending.is_none(){
            self.worker.radio_initialized=self.worker.stop.send(WorkerCommand::RadioProvider(self.ai.service.clone(),self.account.api.clone())).is_ok();
        }
        self.worker.garage_votes.bind(self.account.pending.is_none().then_some(&self.account.api));
        self.ai.cloud.tick();
        if self.account.pending.is_none(){self.experiment.tick(&self.worker.experiment,&self.account.api,self.dashboard && self.dash==DashTab::Overview);}else{self.experiment.cancel();}
        self.reports.bind(&self.account.api, s.live.game, s.session_id);
        self.reports.events(ctx);
        crate::measurements::window(ctx,s.live.game,s.measurement.as_deref().filter(|_|!s.broadcast.manual),||self.broadcast.measurement());
        if self.reports.prompt(ctx){
            self.settings=true;self.settings_page=SettingsPage::General;
        }
        crate::reference::account(&self.worker.reference,&self.account.api);
        self.ducker.update(s.live.game);
        self.overlays.update(ctx, &s, &self.root,self.scale.hud);
        self.voice.sync_account(&self.account.api, &self.store, self.account.pending.is_some() || self.account.delete_requested() || self.account.delete_paused_worker());
        if let Some(line)=self.voice.race(&self.worker.race_voice,&self.account.api) {
            let _=self.worker.stop.send(WorkerCommand::Notice(line));
        }
        let activity=self.community.events(&self.account.api,self.voice.take_notices(),self.dashboard && self.dash==DashTab::Community && ctx.input(|i|i.viewport().minimized!=Some(true)));
        if !activity.is_empty(){let _=self.worker.stop.send(WorkerCommand::Social(activity));}
        self.hotkeys.update(ctx,&s,&self.root,&profile_root(&self.root,self.profile),&self.worker,&mut self.radio,&mut self.voice,&self.store);
        let other_microphone=self.radio.microphone_busy() || self.hotkeys.microphone_busy() || self.voice.microphone_busy() || self.account.pending.is_some() || self.account.delete_requested() || self.account.delete_paused_worker();
        let sound_open = self.settings && self.settings_page == SettingsPage::Sound && ctx.input(|i|i.focused);
        if !sound_open || other_microphone || self.voice.transmitting() {
            self.sound.stop_tests();
        }
        let other_microphone = other_microphone || self.sound.testing_mic();
        self.wake.update(&self.worker,&s,&self.root,self.speech.as_ref(),other_microphone,&self.hotkeys,&profile_root(&self.root,self.profile));
        self.voice_lab.tick(self.settings && self.settings_page==SettingsPage::Voices,s.session_id>0,&self.account.api,&self.root,self.speech.as_ref());
        if !sound_open { self.radio.hidden(); }
        if s.session_id != self.previous_session {
            self.previous_session = s.session_id;
            self.sessions.refresh();
        }
        let before = (self.dashboard, self.settings, self.mini);
        if self.dashboard && self.dash==DashTab::Community {
            self.community.set_paint_car(self.paint.active_car());
        } else {
            self.community.hide_gallery();
        }
        // The drawers and the HUD at the heights the window was planned for (desktop/window.rs).
        let drawn=self.window_plan(ctx);
        if self.settings {
            self.settings_wants=egui::TopBottomPanel::bottom("settings").frame(window::drawer(false)).show_separator_line(false)
                .exact_height(drawn.settings)
                .show(ctx, |ui| scale::at(ui,self.scale.text,"settings-size",|ui|self.settings(ui))).inner;
        }
        let text_scale=self.scale.text;
        let mut controls=|ui:&mut egui::Ui|scale::at(ui,self.scale.hud,"hud-size",|ui|self.cockpit(ui,&s));
        egui::TopBottomPanel::bottom("hud").frame(egui::Frame::NONE).show_separator_line(false)
            .exact_height(drawn.height-drawn.dashboard-drawn.settings).show(ctx, &mut controls);
        if before.0 {
            egui::CentralPanel::default().frame(window::drawer(true)).show(ctx, |ui| scale::at(ui,text_scale,"dashboard-size",|ui| {
                self.dash_header(ui);
                self.dash_page(ui,&s);
            }));
        } else {
            // Nothing above the HUD: what is left of the window (only while it is being resized) stays see-through.
            egui::CentralPanel::default().frame(egui::Frame::NONE).show(ctx, |_| {});
        }
        if let Some(project) = self.community.take_paint_project() {
            match self.paint.apply_project(project) {
                Ok(()) => {
                    self.dash = DashTab::PaintBooth;
                    self.dashboard = true;
                    self.mini = false;
                    ctx.request_repaint();
                }
                Err(reason)=>{let _=self.worker.stop.send(WorkerCommand::Notice(reason));}
            }
        }
        if let Some(item) = self.community.take_paint_livery() {
            self.paint.open_shared(item, self.profile);
            self.dash = DashTab::PaintBooth;
            self.dashboard = true;
            self.mini = false;
            ctx.request_repaint();
        }
        if let Some(draft) = self.paint.take_draft() {
            if self.profile.is_some()
                && self.account.api.user_id() == self.profile
                && self.account.api.is_logged_in()
                && self.account.pending.is_none()
                && !self.account.delete_requested()
            {
                self.community.review_paint(draft, &self.account.api);
                self.dash = DashTab::Community;
                self.dashboard = true;
                self.mini = false;
                ctx.request_repaint();
            }
        }
        self.paint_window(ctx);
        self.paint.finish_frame(ctx, frame);
        let can_prompt = idle && s.live.game.is_none() && !self.mini
            && (!self.dashboard || self.dash != DashTab::PaintBooth);
        if let Some(message) = self.account.auto_prompt(ctx, &self.store, can_prompt) {
            let _ = self.worker.stop.send(WorkerCommand::Notice(message));
        }
        let planned=self.window_plan(ctx);
        if before != (self.dashboard, self.settings, self.mini) || self.last_scale.is_none_or(|old|old!=self.scale)
            || self.shell.is_none_or(|old|(old.height-planned.height).abs()>4. || (old.dashboard-planned.dashboard).abs()>4.)
        {
            let hud_factor=self.scale.hud as f32/100.;let text_factor=self.scale.text as f32/100.;
            let current_width=ctx.input(|i|i.viewport().inner_rect.map_or(1060.,|r|r.width()));
            let old_factor=self.last_scale.map_or(1.,|old|if before.0||before.1{old.hud.max(old.text)as f32/100.}else{old.hud as f32/100.});
            let width=if self.mini{490.*hud_factor}else if before.2{1060.*hud_factor.max(text_factor)}else{
                (current_width/old_factor).max(580.)*if self.dashboard||self.settings{hud_factor.max(text_factor)}else{hud_factor}
            };
            self.last_scale=Some(self.scale);
            let monitor=ctx.input(|i|i.viewport().monitor_size);
            // The HUD keeps its place on the screen: opening the dashboard above it moves the window up (C# DashboardToggle_Click).
            if let Some(outer)=ctx.input(|i|i.viewport().outer_rect) {
                let y=window::top(outer.top(),self.shell,planned,monitor.map(|m|m.y));
                if (y-outer.top()).abs()>0.5 {
                    ctx.send_viewport_cmd(egui::ViewportCommand::OuterPosition(egui::pos2(outer.left(),y)));
                }
            }
            self.shell=Some(planned);
            ctx.send_viewport_cmd(egui::ViewportCommand::InnerSize(egui::vec2(monitor.map_or(width,|m|width.min(m.x)),planned.height)));
        }
        ctx.request_repaint_after(if s.live.game.is_some() {
            POLL_INTERVAL
        } else {
            Duration::from_millis(250)
        });
        self.overlays.finish_input(ctx);
    }
}

#[cfg(debug_assertions)]
mod demo;
#[cfg(debug_assertions)]
pub(crate) fn hud_demo(args: &[String]) -> Result<(), String> {
    demo::run(args)
}

pub fn run() -> Result<(), String> {
    let root = resources::data_root()?;
    start_in(root)
}
fn read_topmost(root: &std::path::Path) -> bool {
    std::fs::read_to_string(root.join("topmost")).unwrap_or_default().trim() != "0"
}
fn window_level(topmost: bool) -> egui::WindowLevel {
    if topmost { egui::WindowLevel::AlwaysOnTop } else { egui::WindowLevel::Normal }
}
fn start_in(root: PathBuf) -> Result<(), String> {
    let options = eframe::NativeOptions {
        // The dashboard and GTK use separate event loops. XWayland can host a
        // real child window across processes. Native Wayland uses a top-level
        // PaintBooth window instead. Respect an explicit choice of Wayland.
        #[cfg(target_os = "linux")]
        event_loop_builder: Some(Box::new(|builder| {
            use winit::platform::x11::EventLoopBuilderExtX11;
            if std::env::var_os("WAYLAND_DISPLAY").is_some()
                && std::env::var_os("DISPLAY").is_some()
                && std::env::var_os("WINIT_UNIX_BACKEND").as_deref() != Some(std::ffi::OsStr::new("wayland"))
                && x11rb::connect(None).is_ok()
            {
                builder.with_x11();
            }
        })),
        viewport: egui::ViewportBuilder::default()
            .with_decorations(false)
            .with_transparent(true)
            .with_window_level(window_level(read_topmost(&root)))
            .with_icon(eframe::icon_data::from_png_bytes(include_bytes!(concat!(env!("OUT_DIR"), "/pitcrew-icon.png"))).map_err(|e|e.to_string())?)
            .with_inner_size([1060.0, cockpit::height(false, false)])
            .with_min_inner_size([300.0, 60.0]),
        ..Default::default()
    };
    eframe::run_native(
        crate::NAME,
        options,
        Box::new(move |cc| Ok(Box::new(Desktop::open(cc, root)?))),
    )
    .map_err(|e| e.to_string())
}
