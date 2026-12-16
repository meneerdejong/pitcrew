//! Port of `LocalTelemetryStore.Welcome.cs`.
//!
//! What Jack's welcome at start-up looks back on (WelcomeBack): the last session with a timed lap, the earlier
//! sessions on that track (SessionMemory, as the coaches remember them on track), and the corner Jack worked on
//! there with that car.

use super::dotnet::{debug_line, p, query_first, scalar, MdsRow, StoreResult};
use super::local_telemetry_store::LocalTelemetryStore;
use super::memory::{read_session_memories, table_exists, MEMORY_SESSIONS};
use pitcrew_core::coaching::{
    CornerNameCatalog, SessionRecall, TrackCornerMap, TrackTurn, WelcomeBack, WelcomeFacts,
};
use rusqlite::types::Value;
use rusqlite::Connection;

/// The game's driver name of the last session, kept for the welcome of a player without an account (local only).
pub const GAME_DRIVER_NAME_SETTING: &str = "ui_game_driver_name";

/// Also for the test tools, on their own read-only connection.
pub fn read_welcome_facts(conn: &Connection, name: Option<&str>) -> StoreResult<Option<WelcomeFacts>> {
    let last = query_first(
        conn,
        "
                SELECT IFNULL(s.game_name, ''), IFNULL(s.track, ''), IFNULL(s.track_variation, ''), IFNULL(s.car, ''),
                       (SELECT COUNT(*) FROM sessions c WHERE EXISTS (SELECT 1 FROM lap_times l WHERE l.session_id = c.id AND l.lap_time > 0))
                FROM sessions s
                WHERE EXISTS (SELECT 1 FROM lap_times l WHERE l.session_id = s.id AND l.lap_time > 0)
                ORDER BY s.id DESC LIMIT 1",
        &[],
        |r| Ok((r.m_string(0)?, r.m_string(1)?, r.m_string(2)?, r.m_string(3)?, r.m_int32(4)?)),
    )?;
    let Some((game, track, variation, car, sessions)) = last else { return Ok(None) };

    let memories = read_session_memories(conn, &game, &track, &variation, 0, MEMORY_SESSIONS)?;
    if memories.is_empty() {
        return Ok(None);
    }
    let wet = memories[0].wet;
    let recall = SessionRecall::new(memories, &car, wet);

    let mut focus: Option<TrackTurn> = None;
    if table_exists(conn, "coach_focus")? {
        let turn = match scalar(
            conn,
            "SELECT turn_number FROM coach_focus WHERE game = $g AND track = $t AND variation = $v AND car = $c",
            &p! { "$g" => &game, "$t" => &track, "$v" => &variation, "$c" => &car },
        )? {
            Some(Value::Integer(n)) => Some(n as i32),
            _ => None,
        };
        if let Some(number) = turn {
            focus = Some(named_turn(conn, &game, &track, &variation, number)?);
        }
    }

    Ok(Some(WelcomeFacts {
        name: WelcomeBack::spoken_name(name),
        sessions,
        track: WelcomeBack::spoken_track(Some(&track)),
        recall: Some(recall),
        focus_turn: focus,
    }))
}

/// The corner on the saved map with the names and the circuit's numbers Jack uses on track; a bare corner with only
/// its number when there is no map.
fn named_turn(conn: &Connection, game: &str, track: &str, variation: &str, number: i32) -> StoreResult<TrackTurn> {
    let mut map: Option<TrackCornerMap> = None;
    if table_exists(conn, "coach_track_maps")? {
        if let Some(Value::Text(json)) = scalar(
            conn,
            "SELECT map_json FROM coach_track_maps WHERE game = $g AND track = $t AND variation = $v",
            &p! { "$g" => game, "$t" => track, "$v" => variation },
        )? {
            map = TrackCornerMap::from_json(&json);
        }
    }
    let Some((mut map, index)) = map.and_then(|map| map.index_of_number(number).map(|index| (map, index))) else {
        return Ok(TrackTurn { number, ..TrackTurn::default() });
    };
    map.apply_official_numbers(track, variation);
    map.clear_names();
    let (names, exact) = CornerNameCatalog::names_for(game, track, variation);
    map.apply_names(&names, exact);
    Ok(map.turns[index].clone())
}

impl LocalTelemetryStore {
    /// Background thread. `None` when nothing was driven yet (or the database cannot be read).
    pub fn read_welcome_facts(&self, name: Option<&str>) -> Option<WelcomeFacts> {
        match self.create_read_connection().and_then(|conn| read_welcome_facts(&conn, name)) {
            Ok(facts) => facts,
            Err(e) => {
                debug_line(&format!("[LocalStore] ReadWelcomeFacts: {e}"));
                None
            }
        }
    }
}
