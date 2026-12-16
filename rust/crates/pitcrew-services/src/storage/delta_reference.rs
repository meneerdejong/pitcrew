//! Port of `LocalTelemetryStore.DeltaReference.cs`.
//!
//! The C# has two `GetPersonalBestTrace` overloads; the one here, with the layout and the cancellation, is
//! `get_personal_best_trace_for_layout`.

use super::dotnet::{debug_line, p, query, MdsRow, StoreError, StoreResult};
use super::local_telemetry_store::{resolve_telemetry_lap, LocalTelemetryStore};
use pitcrew_core::timing::LapTrace;

/// `string.IsNullOrWhiteSpace`.
fn blank(text: Option<&str>) -> bool {
    text.is_none_or(|t| t.chars().all(char::is_whitespace))
}

/// Whether a live frame identifies its circuit well enough to compare laps. AMS2 and RaceRoom name every layout, so
/// a blank one there means the name has not arrived yet. BeamNG, the rally games, LMU, ACC and AC's single-layout
/// circuits never send one, so blank is simply their layout.
pub fn known_delta_circuit(
    game: Option<&str>,
    track: Option<&str>,
    variation: Option<&str>,
    car: Option<&str>,
    track_length: f32,
) -> bool {
    !blank(game)
        && !blank(track)
        && !blank(car)
        && track_length.is_finite()
        && track_length > 0.0
        && (!blank(variation)
            || !matches!(game, Some("Automobilista 2" | "AMS2" | "RaceRoom Racing Experience" | "RR")))
}

impl LocalTelemetryStore {
    /// A saved lap is a personal reference only when game, circuit, layout, car and length all match.
    /// An absent game, car or length, or a layout that has not arrived, is unknown rather than evidence of the same
    /// circuit.
    ///
    /// `cancelled`: asked between the steps; when it says yes the result is `Err(StoreError::Cancelled)` (the C#
    /// `OperationCanceledException`). Every other failure is logged and gives `Ok(None)`.
    pub fn get_personal_best_trace_for_layout(
        &self,
        game: &str,
        track: &str,
        variation: Option<&str>,
        car: &str,
        track_length: f32,
        cancelled: &dyn Fn() -> bool,
    ) -> StoreResult<Option<LapTrace>> {
        if !known_delta_circuit(Some(game), Some(track), variation, Some(car), track_length) {
            return Ok(None);
        }
        let check = || if cancelled() { Err(StoreError::Cancelled) } else { Ok(()) };
        let found = (|| -> StoreResult<Option<LapTrace>> {
            check()?;
            let connection = self.create_read_connection()?;
            const BATCH_SIZE: i32 = 32;
            let mut offset = 0;
            loop {
                check()?;
                let mut candidates: Vec<(i64, i32, f64)> = Vec::new();
                query(
                    &connection,
                    "SELECT lt.session_id, lt.lap_number, lt.lap_time
                        FROM lap_times lt JOIN sessions s ON s.id = lt.session_id
                        WHERE s.game_name = @game AND s.track = @track AND COALESCE(s.track_variation, '') = @variation AND s.car = @car
                          AND s.track_length > 0 AND ABS(s.track_length - @length) <= @length * 0.02
                          AND lt.valid = 1 AND lt.lap_time > 0
                        ORDER BY lt.lap_time, lt.id LIMIT @limit OFFSET @offset",
                    &p! {
                        "@game" => game,
                        "@track" => track,
                        "@variation" => variation.unwrap_or(""),
                        "@car" => car,
                        "@length" => track_length,
                        "@limit" => BATCH_SIZE,
                        "@offset" => offset,
                    },
                    |r| {
                        check()?;
                        candidates.push((r.m_int64(0)?, r.m_int32(1)?, r.m_double(2)?));
                        Ok(())
                    },
                )?;
                for (session, lap, time) in &candidates {
                    check()?;
                    let telemetry_lap = resolve_telemetry_lap(&connection, *session, *lap, Some(*time))?;
                    let mut frames: Vec<(f32, f32)> = Vec::new();
                    query(
                        &connection,
                        "SELECT lap_distance, lap_time FROM telemetry
                            WHERE session_id = @sid AND lap = @lap AND lap_distance IS NOT NULL AND lap_time IS NOT NULL
                            ORDER BY timestamp, id",
                        &p! { "@sid" => *session, "@lap" => telemetry_lap },
                        |r| {
                            check()?;
                            frames.push((r.m_float(0)?, r.m_float(1)?));
                            Ok(())
                        },
                    )?;
                    if track_length > 100.0
                        && !frames.is_empty()
                        && frames.iter().map(|f| f.0).fold(f32::NEG_INFINITY, f32::max) <= 1.01
                    {
                        frames = frames.iter().map(|f| (f.0 * track_length, f.1)).collect();
                    }
                    if let Some(trace) = LapTrace::from_frames(frames, track_length, *time as f32) {
                        if !trace.irregular()
                            && trace.flying_start()
                            && trace.end_distance() - trace.start_distance() >= track_length * 0.9
                        {
                            return Ok(Some(trace));
                        }
                    }
                }
                if (candidates.len() as i32) < BATCH_SIZE {
                    return Ok(None);
                }
                offset += BATCH_SIZE;
            }
        })();
        match found {
            Err(StoreError::Cancelled) if cancelled() => Err(StoreError::Cancelled),
            Err(e) => {
                debug_line(&format!("[LocalStore] GetPersonalBestTrace: {e}"));
                Ok(None)
            }
            ok => ok,
        }
    }
}
