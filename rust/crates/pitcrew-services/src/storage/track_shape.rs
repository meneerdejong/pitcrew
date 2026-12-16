//! Port of `LocalTelemetryStore.TrackShape.cs`.

use super::dotnet::{debug_line, p, query, MdsRow, StoreResult};
use super::local_telemetry_store::LocalTelemetryStore;
use super::telemetry_models::LocalLapPositionPoint;

/// A driver's own recorded line, not the track centre or a legal track boundary.
#[derive(Debug, Clone, PartialEq)]
pub struct DrivenTrackShape {
    pub track_length: f64,
    pub points: Vec<LocalLapPositionPoint>,
}

/// Reject incomplete, discontinuous or invalid position samples; this does not establish track edges.
pub fn is_complete_driven_track_shape(points: &[LocalLapPositionPoint], length: f64) -> bool {
    if !length.is_finite() || length < 500.0 || points.len() < 30 || points.len() > 100_000 {
        return false;
    }
    let last = &points[points.len() - 1];
    if points[0].dist > length * 0.05 || last.dist < length * 0.95 || last.dist > length * 1.05 {
        return false;
    }
    fn distance(a: &LocalLapPositionPoint, b: &LocalLapPositionPoint) -> f64 {
        ((a.x - b.x) * (a.x - b.x) + (a.z - b.z) * (a.z - b.z)).sqrt()
    }
    let max_gap = f64::max(40.0, f64::min(150.0, length * 0.03));
    let mut travelled = 0.0;
    for (i, p) in points.iter().enumerate() {
        if !p.x.is_finite() || !p.z.is_finite() || !p.dist.is_finite() || p.dist < 0.0 {
            return false;
        }
        if i == 0 {
            continue;
        }
        let prev = &points[i - 1];
        let step = distance(p, prev);
        if p.dist <= prev.dist || p.dist - prev.dist > max_gap || step > max_gap {
            return false;
        }
        travelled += step;
    }
    travelled >= length * 0.5 && travelled <= length * 2.0 && distance(&points[0], last) <= max_gap
}

impl LocalTelemetryStore {
    /// Find a complete recorded lap for this exact game and layout. No cross-game or same-length fallback.
    pub fn load_driven_track_shape(&self, game: &str, track: &str, variation: &str) -> Option<DrivenTrackShape> {
        if game.trim().is_empty() || track.trim().is_empty() {
            return None;
        }
        let mut candidates: Vec<(i32, i32, f64, f64)> = Vec::new();
        let read = (|| -> StoreResult<()> {
            let conn = self.create_read_connection()?;
            query(
                &conn,
                "SELECT l.session_id, l.lap_number, l.lap_time, s.track_length
                FROM lap_times l JOIN sessions s ON s.id = l.session_id
                WHERE s.game_name = @game AND s.track = @track AND COALESCE(s.track_variation, '') = @variation
                    AND l.valid = 1 AND l.lap_time > 0 AND s.track_length >= 500
                ORDER BY l.lap_time ASC LIMIT 12",
                &p! { "@game" => game, "@track" => track, "@variation" => variation },
                |r| {
                    candidates.push((r.m_int32(0)?, r.m_int32(1)?, r.m_double(2)?, r.m_double(3)?));
                    Ok(())
                },
            )
        })();
        if let Err(e) = read {
            // The C# catches a database error and an InvalidOperationException here and lets anything else through;
            // on this path the port has no other kind of error.
            debug_line(&format!("[LocalStore] LoadDrivenTrackShape: {e}"));
            return None;
        }
        for (session, lap, time, length) in candidates {
            let points = self.get_lap_positions_local(session, lap, Some(time));
            if is_complete_driven_track_shape(&points, length) {
                return Some(DrivenTrackShape { track_length: length, points });
            }
        }
        None
    }
}
