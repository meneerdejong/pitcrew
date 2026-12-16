//! Port of `LocalTelemetryStore.Practice.cs`.
//!
//! What the coaches remember between sessions (Docs/research/driving-coaching.md §10.6, spaced review): the corner
//! Jack worked on last with this car on this track, and the best laps of earlier practice sessions for Carlo's
//! plateau check.

use super::dotnet::{
    convert_to_i64, debug_line, exec, p, query, query_first, scalar, DateTime, MdsRow, SdsRow, StoreError, StoreResult,
};
use super::focus_point::{CoachFocusPlan, FocusPoint};
use super::local_telemetry_store::{add_missing_columns, json_get_int32, LocalTelemetryStore};
use super::schema::{crlf, PRACTICE_SCHEMA};
use pitcrew_core::championship::json as dotnet_json;
use rusqlite::types::Value;
use rusqlite::Connection;
use serde::Serialize;
use serde_json::Value as Json;

pub(crate) fn ensure_practice_tables(conn: &Connection) -> StoreResult<()> {
    let schema = crlf(PRACTICE_SCHEMA);
    add_missing_columns(conn, &schema)?;
    conn.execute_batch(&schema)?;
    Ok(())
}

/// One point as `coach_focus_plan.points` holds it.
#[derive(Serialize)]
struct SavedPoint<'a> {
    corner: i32,
    aspect: &'a str,
    why: Option<&'a str>,
}

fn key_not_found(key: &str) -> StoreError {
    StoreError::Format(format!("The given key '{key}' was not present in the dictionary."))
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn save_coach_focus(
    conn: &Connection,
    game: &str,
    track: &str,
    variation: &str,
    car: &str,
    session_id: i32,
    turn_number: i32,
    finding: &str,
    rung: i32,
) {
    let saved = exec(
        conn,
        "
                INSERT OR REPLACE INTO coach_focus (game, track, variation, car, session_id, turn_number, finding, rung, saved_at)
                VALUES (@g, @t, @v, @c, @s, @n, @f, @r, @u)",
        &p! {
            "@g" => game,
            "@t" => track,
            "@v" => variation,
            "@c" => car,
            "@s" => if session_id > 0 { Some(session_id) } else { None },
            "@n" => turn_number,
            "@f" => finding,
            "@r" => rung,
            "@u" => DateTime::utc_now().to_o(),
        },
    );
    if let Err(e) = saved {
        debug_line(&format!("[LocalStore] SaveCoachFocus: {e}"));
    }
}

impl LocalTelemetryStore {
    /// Only from the UI thread: the plan an AI debrief made for the next session (FocusPoint,
    /// Docs/PLAN-AI-COACHING.md part 4). The whole plan is kept for the next debrief (`get_coach_focus_plan`), and its
    /// first point becomes Jack's focus corner for the next session with this car here (coach_focus). Not when the
    /// debriefed session is no longer the latest with this car here, or Jack's own focus is from a later session: an
    /// old report opened again must not undo newer work.
    ///
    /// Returns `None` when saved, otherwise why not (for the log).
    pub fn save_coach_focus_plan(&self, points: &[FocusPoint]) -> Option<String> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Some("no database".to_string()) };
        if points.is_empty() {
            return Some("no points".to_string());
        }
        let session_id = points[0].session_id;
        let saved = (|| -> StoreResult<Option<String>> {
            let Some((game, track, variation, car)) = query_first(
                conn,
                "SELECT IFNULL(game_name, ''), track, IFNULL(track_variation, ''), car
                                                 FROM sessions WHERE id = @s",
                &p! { "@s" => session_id },
                |r| Ok((r.string(0)?, r.string(1)?, r.string(2)?, r.string(3)?)),
            )?
            else {
                return Ok(Some(format!("session {session_id} not found")));
            };
            let later = scalar(
                conn,
                "SELECT COUNT(*) FROM sessions s
                    WHERE s.id > @s AND IFNULL(s.game_name, '') = @g AND s.track = @t AND IFNULL(s.track_variation, '') = @v AND s.car = @c
                      AND EXISTS (SELECT 1 FROM lap_times l WHERE l.session_id = s.id AND l.lap_time > 0)",
                &p! { "@s" => session_id, "@g" => &game, "@t" => &track, "@v" => &variation, "@c" => &car },
            )?;
            if convert_to_i64(later)? > 0 {
                return Ok(Some("a later session with this car here was driven since".to_string()));
            }
            let focus = scalar(
                conn,
                "SELECT session_id FROM coach_focus
                    WHERE game = @g AND track = @t AND variation = @v AND car = @c",
                &p! { "@g" => &game, "@t" => &track, "@v" => &variation, "@c" => &car },
            )?;
            if matches!(focus, Some(Value::Integer(focus_session)) if focus_session > i64::from(session_id)) {
                return Ok(Some("Jack's focus is from a later session".to_string()));
            }

            let saved_points: Vec<SavedPoint> = points
                .iter()
                .map(|point| SavedPoint { corner: point.corner, aspect: &point.aspect, why: point.why.as_deref() })
                .collect();
            let json = dotnet_json::to_string(&saved_points);
            exec(
                conn,
                "INSERT OR REPLACE INTO coach_focus_plan (game, track, variation, car, session_id, points, saved_at)
                                                 VALUES (@g, @t, @v, @c, @s, @p, @u)",
                &p! {
                    "@g" => &game,
                    "@t" => &track,
                    "@v" => &variation,
                    "@c" => &car,
                    "@s" => session_id,
                    "@p" => json,
                    "@u" => DateTime::utc_now().to_o(),
                },
            )?;
            let first = &points[0];
            let finding = first.finding_name().ok_or_else(|| key_not_found(&first.aspect))?;
            let rung = first.rung().ok_or_else(|| key_not_found(&first.aspect))?;
            save_coach_focus(conn, &game, &track, &variation, &car, session_id, first.corner, finding, rung as i32);
            Ok(None)
        })();
        match saved {
            Ok(why_not) => why_not,
            Err(e) => {
                debug_line(&format!("[LocalStore] SaveCoachFocusPlan: {e}"));
                Some(e.message())
            }
        }
    }

    /// The plan of the last AI debrief with this car here, from a session before `before_session_id`; `None` if
    /// none.
    pub fn get_coach_focus_plan(
        &self,
        game: &str,
        track: &str,
        variation: &str,
        car: &str,
        before_session_id: i32,
    ) -> Option<CoachFocusPlan> {
        let read = (|| -> StoreResult<Option<CoachFocusPlan>> {
            let conn = self.create_read_connection()?;
            let row = query_first(
                &conn,
                "SELECT session_id, points, saved_at FROM coach_focus_plan
                WHERE game = $g AND track = $t AND variation = $v AND car = $c AND session_id < $b",
                &p! { "$g" => game, "$t" => track, "$v" => variation, "$c" => car, "$b" => before_session_id },
                |r| Ok((r.m_int32(0)?, r.m_string(1)?, r.m_string(2)?)),
            )?;
            let Some((session_id, points_json, saved_at)) = row else { return Ok(None) };
            let doc: Json = serde_json::from_str(&points_json)?;
            let list = doc
                .as_array()
                .ok_or_else(|| StoreError::InvalidOperation("The requested operation requires an element of type 'Array'.".to_string()))?;
            let mut points = Vec::new();
            for point in list {
                let corner = json_get_int32(point.get("corner").ok_or_else(|| key_not_found("corner"))?)?;
                let aspect = match point.get("aspect").ok_or_else(|| key_not_found("aspect"))? {
                    Json::String(text) => text.clone(),
                    Json::Null => String::new(),
                    _ => {
                        return Err(StoreError::InvalidOperation(
                            "The requested operation requires an element of type 'String'.".to_string(),
                        ))
                    }
                };
                let why = point.get("why").and_then(Json::as_str);
                let point = FocusPoint::new(session_id, corner, &aspect, why);
                if point.is_known_aspect() {
                    points.push(point);
                }
            }
            let saved = DateTime::try_parse(&saved_at).ok_or_else(|| {
                StoreError::Format(format!("String '{saved_at}' was not recognized as a valid DateTime."))
            })?;
            Ok(if points.is_empty() {
                None
            } else {
                Some(CoachFocusPlan { session_id, saved_utc: saved.to_universal_time(), points })
            })
        })();
        match read {
            Ok(plan) => plan,
            Err(e) => {
                debug_line(&format!("[LocalStore] GetCoachFocusPlan: {e}"));
                None
            }
        }
    }

    /// Only from the UI thread: the corner Jack works on now, replacing what was there for this car and track.
    #[allow(clippy::too_many_arguments)]
    pub fn save_coach_focus(
        &self,
        game: &str,
        track: &str,
        variation: &str,
        car: &str,
        session_id: i32,
        turn_number: i32,
        finding: &str,
        rung: i32,
    ) {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return };
        save_coach_focus(conn, game, track, variation, car, session_id, turn_number, finding, rung);
    }

    /// The corner Jack worked on last time with this car on this track, from an earlier session; `None` if none.
    pub fn get_coach_focus_turn(
        &self,
        game: &str,
        track: &str,
        variation: &str,
        car: &str,
        exclude_session_id: i32,
    ) -> Option<i32> {
        let read = (|| -> StoreResult<Option<i32>> {
            let conn = self.create_read_connection()?;
            let value = scalar(
                &conn,
                "SELECT turn_number FROM coach_focus
                WHERE game = $g AND track = $t AND variation = $v AND car = $c AND IFNULL(session_id, -1) != $x",
                &p! { "$g" => game, "$t" => track, "$v" => variation, "$c" => car, "$x" => exclude_session_id },
            )?;
            Ok(match value {
                Some(Value::Integer(n)) => Some(n as i32),
                _ => None,
            })
        })();
        match read {
            Ok(turn) => turn,
            Err(e) => {
                debug_line(&format!("[LocalStore] GetCoachFocusTurn: {e}"));
                None
            }
        }
    }

    /// The best valid lap of each earlier practice-like session (practice, qualifying, time attack) with this car on
    /// this track, newest first; only sessions with at least three valid laps.
    ///
    /// `wet`: only sessions with rain (true) or without (false); `None`: any (a wet best is no plateau for dry).
    #[allow(clippy::too_many_arguments)]
    pub fn get_recent_practice_bests(
        &self,
        game: &str,
        track: &str,
        variation: &str,
        car: &str,
        exclude_session_id: i32,
        limit: i32,
        wet: Option<bool>,
    ) -> Vec<f32> {
        let mut bests = Vec::new();
        let read = (|| -> StoreResult<()> {
            let conn = self.create_read_connection()?;
            query(
                &conn,
                "
                SELECT MIN(l.lap_time) FROM sessions s JOIN lap_times l ON l.session_id = s.id
                WHERE s.track = $t AND IFNULL(s.track_variation, '') = $v AND IFNULL(s.game_name, '') = $g AND s.car = $c
                  AND s.id != $x AND s.session_type IN ('Practice', 'Qualify', 'TimeAttack', 'Test')
                  AND l.valid = 1 AND l.lap_time > 0
                  AND ($w IS NULL OR $w = EXISTS (SELECT 1 FROM telemetry tw WHERE tw.session_id = s.id AND tw.rain_density > 0.05))
                GROUP BY s.id HAVING COUNT(*) >= 3
                ORDER BY s.id DESC LIMIT $n",
                &p! {
                    "$w" => wet.map(i32::from),
                    "$t" => track,
                    "$v" => variation,
                    "$g" => game,
                    "$c" => car,
                    "$x" => exclude_session_id,
                    "$n" => limit,
                },
                |r| {
                    bests.push(r.m_double(0)? as f32);
                    Ok(())
                },
            )
        })();
        if let Err(e) = read {
            debug_line(&format!("[LocalStore] GetRecentPracticeBests: {e}"));
        }
        bests
    }

    /// The local id of a session the server knows by `server_id`; `None` if it was not driven here.
    pub fn local_session_id_for_server(&self, server_id: i32) -> Option<i32> {
        let read = (|| -> StoreResult<Option<i32>> {
            let conn = self.create_read_connection()?;
            let value =
                scalar(&conn, "SELECT id FROM sessions WHERE server_id = $s ORDER BY id DESC LIMIT 1", &p! { "$s" => server_id })?;
            Ok(match value {
                Some(Value::Integer(id)) => Some(id as i32),
                _ => None,
            })
        })();
        match read {
            Ok(id) => id,
            Err(e) => {
                debug_line(&format!("[LocalStore] LocalSessionIdForServer: {e}"));
                None
            }
        }
    }

    /// The car and its class of a local session, or `None`.
    pub fn get_session_car(&self, session_id: i32) -> Option<(String, String)> {
        let read = (|| -> StoreResult<Option<(String, String)>> {
            let conn = self.create_read_connection()?;
            query_first(
                &conn,
                "SELECT IFNULL(car, ''), IFNULL(car_class, '') FROM sessions WHERE id = $id",
                &p! { "$id" => session_id },
                |r| Ok((r.m_string(0)?, r.m_string(1)?)),
            )
        })();
        match read {
            Ok(car) => car,
            Err(e) => {
                debug_line(&format!("[LocalStore] GetSessionCar: {e}"));
                None
            }
        }
    }

    /// Game, track, layout and length of a local session (for its corner map), or `None`.
    pub fn get_session_track_info(&self, session_id: i32) -> Option<(String, String, String, f32)> {
        let read = (|| -> StoreResult<Option<(String, String, String, f32)>> {
            let conn = self.create_read_connection()?;
            query_first(
                &conn,
                "SELECT IFNULL(game_name, ''), IFNULL(track, ''), IFNULL(track_variation, ''), IFNULL(track_length, 0)
                FROM sessions WHERE id = $id",
                &p! { "$id" => session_id },
                |r| Ok((r.m_string(0)?, r.m_string(1)?, r.m_string(2)?, r.m_double(3)? as f32)),
            )
        })();
        match read {
            Ok(info) => info,
            Err(e) => {
                debug_line(&format!("[LocalStore] GetSessionTrackInfo: {e}"));
                None
            }
        }
    }
}
