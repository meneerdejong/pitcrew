//! Record the lap times and duels of the field beside the exact AI skills loaded by AMS2.
use pitcrew_core::{
    championship::{ams2_install, AiLapLog},
    models::TelemetryData,
};
use pitcrew_services::{logging::AppLog, storage::LocalTelemetryStore};
use std::time::{SystemTime, UNIX_EPOCH};

pub(super) fn start(game: &str, id: i32) -> Option<AiLapLog> {
    if game != "Automobilista 2" || id <= 0 {
        return None;
    }
    let files = AiLapLog::read_files(ams2_install::custom_ai_drivers_dir().as_deref());
    let mut log = AiLapLog::new();
    log.start_session(id, &files);
    Some(log)
}
pub(super) fn frame(
    log: &mut Option<AiLapLog>,
    store: &LocalTelemetryStore,
    frame: &TelemetryData,
) {
    let Some(active) = log.as_mut() else {
        return;
    };
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs_f64();
    let result = active
        .frame(frame, now)
        .iter()
        .try_for_each(|lap| store.save_ai_lap(lap))
        .and_then(|_| {
            active
                .take_duels()
                .iter()
                .try_for_each(|duel| store.save_ai_duel(duel))
        });
    if let Err(e) = result {
        AppLog::sync().append(&format!("AMS2 AI lap recording: {e}\n"));
        *log = None;
    }
}
