//! Port of `LocalRatingCalculator.cs`: the Safety Rating (0-5) and the XP of a session, kept in the local database
//! (`local_driver_ratings`, `local_rating_history`). When the server is there, its ratings count.

use super::post_session_analyzer::SessionAnalysis;
use super::stand_ins::Texts;
use super::text::{args, round_digits, sum};
use crate::storage::dotnet::{debug_line, exec, p, query, query_first, transaction, MdsRow, StoreError, StoreResult};
use crate::storage::local_telemetry_database::{create_connection, DEFAULT_TIMEOUT_SECONDS};
use crate::storage::LocalTelemetryStore;
use rusqlite::Connection;
use pitcrew_core::championship::dotnet::{clamp_f32, contains_ignore_case};
use serde::de::{MapAccess, Visitor};
use serde::ser::SerializeMap;
use serde::{Deserialize, Deserializer, Serialize, Serializer};

// XP level thresholds
const XP_LEVELS: [(i32, &str); 6] =
    [(0, "Rookie"), (500, "Amateur"), (1500, "Semi-Pro"), (3500, "Pro"), (7000, "Elite"), (15000, "Legend")];

// Safety Rating classes
const SR_CLASSES: [(f32, &str); 5] = [(4.50, "S"), (3.50, "A"), (2.50, "B"), (1.50, "C"), (0.00, "D")];

/// Local Safety Rating and XP calculator. Calculates SR (0-5) and XP per session, stores in local SQLite.
pub struct LocalRatingCalculator<'a> {
    store: &'a LocalTelemetryStore,
    texts: &'a dyn Texts,
}

impl<'a> LocalRatingCalculator<'a> {
    pub fn new(store: &'a LocalTelemetryStore, texts: &'a dyn Texts) -> Self {
        LocalRatingCalculator { store, texts }
    }

    /// Calculate Safety Rating for a single session (0.00 - 5.00).
    pub fn calculate_session_safety_rating(&self, analysis: &SessionAnalysis) -> f32 {
        let safety = analysis.safety_metrics.as_ref();
        let off_track_pct = safety.map_or(0.0, |s| s.off_track_pct);
        let crashes_per_hour = safety.map_or(0.0, |s| s.crashes_per_hour);
        let damage_total = safety.map_or(0.0, |s| s.damage_total);
        let overlap_pct = analysis.braking_analysis.as_ref().map_or(0.0, |b| b.brake_throttle_overlap_pct);
        let valid_pct = safety.map_or(100.0, |s| s.valid_laps_pct);
        let off_track_events = safety.map_or(0, |s| s.off_track_events);

        // Component scores (each 0-5) with their weight. What the game does not report is left out and the other
        // weights count for the whole (rating_calculator.py, 21 October 2026): offs and crashes only in AMS2, damage
        // only on the 0..1 scale, valid laps only when there were laps. A perfect 5 for the unknown put every AC and
        // LMU driver above every AMS2 driver.
        let surface = safety.is_none_or(|s| s.surface_known);
        let mut parts: Vec<(f32, f32)> = Vec::new();
        // Rally: left-foot braking (throttle and brake together) is how those cars are driven, not a fault
        let rally = contains_ignore_case(&analysis.game_name, "Rally") || contains_ignore_case(&analysis.game_name, "Richard Burns");
        let at_least_zero = |x: f32| super::text::max(0.0, x);
        if !rally {
            parts.push((at_least_zero(5.0 - overlap_pct * 2.0), 0.10));
        }
        if surface {
            parts.push((at_least_zero(5.0 - off_track_pct * 0.5), 0.25));
            parts.push((at_least_zero(5.0 - crashes_per_hour * 1.0), 0.25));
            parts.push((if off_track_events == 0 { 5.0 } else { 0.0 }, 0.10));
        }
        if safety.is_none_or(|s| s.damage_comparable) {
            parts.push((at_least_zero(5.0 - damage_total * 50.0), 0.15));
        }
        if !analysis.lap_times.is_empty() {
            parts.push((valid_pct / 100.0 * 5.0, 0.15));
        }

        if parts.is_empty() {
            return 3.0; // nothing to judge: the starting rating
        }
        let sr = sum(parts.iter().map(|(score, weight)| score * weight)) / sum(parts.iter().map(|(_, weight)| *weight));
        round_digits(clamp_f32(sr, 0.0, 5.0), 2)
    }

    /// Calculate XP earned for a single session: the total and what it is made of. An error is the JSON of the
    /// personal bests in the database not reading (the C# lets that `JsonException` through).
    pub fn calculate_session_xp(&self, analysis: &SessionAnalysis) -> StoreResult<(i32, Vec<(String, i32)>)> {
        let l = self.texts;
        let mut xp = 0;
        let mut reasons: Vec<(String, i32)> = Vec::new();

        let total_laps = analysis.lap_times.len() as i32;
        let valid_laps = analysis.valid_laps.len() as i32;
        let duration = analysis.duration_minutes;

        // Session completed (>=3 laps)
        if total_laps >= 3 {
            xp += 100;
            reasons.push((l.get("rating.session_completed"), 100));
        }

        // Per valid lap
        let lap_xp = valid_laps * 10;
        xp += lap_xp;
        if lap_xp > 0 {
            reasons.push((l.format("rating.valid_laps", args![valid_laps]), lap_xp));
        }

        // Consistency bonus (standard deviation < 2 s over the comparable laps, >= 5 valid laps), as the server
        if analysis.lap_time_std > 0.0 && analysis.lap_time_std < 2.0 && valid_laps >= 5 {
            xp += 25;
            reasons.push((l.get("rating.consistency_bonus"), 25));
        }

        // Improvement trend: more than a second faster over the session, as the server (the trend text was compared
        // with another translation key)
        if analysis.lap_time_trend_seconds < -1.0 {
            xp += 15;
            reasons.push((l.get("rating.improvement_over_session"), 15));
        }

        // Clean session (0 crashes, <2% off-track); where the game reports neither, every lap valid
        let safety = analysis.safety_metrics.as_ref();
        let crashes = safety.map_or(99, |s| s.crash_count);
        let off_track = safety.map_or(99.0, |s| s.off_track_pct);
        let clean = if safety.is_some_and(|s| !s.surface_known) {
            total_laps > 0 && valid_laps == total_laps
        } else {
            crashes == 0 && off_track < 2.0
        };
        if clean {
            xp += 100;
            reasons.push((l.get("rating.clean_session"), 100));
        }

        // Wet session
        if analysis.fuel_analysis.as_ref().is_some_and(|f| f.is_wet) || analysis.rain_density > 0.1 {
            xp += 50;
            reasons.push((l.get("rating.wet_session"), 50));
        }

        // Long session (>30 min)
        if duration > 30.0 {
            xp += 25;
            reasons.push((l.get("rating.long_session"), 25));
        }

        // New track / new car / personal best — check against stored personal_bests
        let pb_data = match self.get_current_ratings().and_then(|c| c.personal_bests_json) {
            Some(json) => PersonalBestsData::from_json(&json)?,
            None => Some(PersonalBestsData::default()),
        };
        let pb = pb_data.as_ref();

        if !analysis.track.is_empty() && !pb.and_then(|d| d.tracks.as_ref()).is_some_and(|t| t.contains(&analysis.track)) {
            xp += 75;
            reasons.push((l.get("rating.new_track"), 75));
        }

        if !analysis.car.is_empty() && !pb.and_then(|d| d.cars.as_ref()).is_some_and(|c| c.contains(&analysis.car)) {
            xp += 50;
            reasons.push((l.get("rating.new_car"), 50));
        }

        // Personal best
        if analysis.best_lap_time > 0.0 && !analysis.track.is_empty() {
            // (`GetValueOrDefault`: 0 for a track that is not in the list, so a first time on a track is no personal
            // best here; only without a list at all is there no time to beat)
            let track_pb = pb.and_then(|d| d.track_bests.as_ref()).map(|b| b.get(&analysis.track).unwrap_or(0.0));
            if track_pb.is_none_or(|best| analysis.best_lap_time < best) {
                xp += 50;
                reasons.push((l.get("rating.personal_best"), 50));
            }
        }

        Ok((xp, reasons))
    }

    /// Update running ratings in local_driver_ratings table.
    pub fn update_driver_ratings(
        &self,
        session_id: i64,
        analysis: &SessionAnalysis,
        session_sr: f32,
        session_xp: i32,
    ) -> StoreResult<LocalDriverRatings> {
        let conn = create_connection(&self.store.get_database_path(), false, DEFAULT_TIMEOUT_SECONDS)?;
        transaction(&conn, || Self::write_ratings(&conn, session_id, analysis, session_sr, session_xp))
    }

    /// The recorder may see the same finished event twice. Serialize that decision with both rating writes.
    pub fn record_finished_session(&self, session_id:i64, analysis:&SessionAnalysis, session_sr:f32, session_xp:i32) -> StoreResult<()> {
        let conn=create_connection(&self.store.get_database_path(),false,DEFAULT_TIMEOUT_SECONDS)?;
        transaction(&conn, || {
            let counted:bool=conn.query_row("SELECT EXISTS(SELECT 1 FROM local_rating_history WHERE session_id=?1)",[session_id],|row|row.get(0))?;
            if !counted { Self::write_ratings(&conn,session_id,analysis,session_sr,session_xp)?; }
            Ok(())
        })
    }

    fn write_ratings(conn:&Connection, session_id:i64, analysis:&SessionAnalysis, session_sr:f32, session_xp:i32)->StoreResult<LocalDriverRatings>{
        let existing=Self::read_current(conn)?.unwrap_or_default();

        // Safety Rating: weighted moving average
        let new_sr = if existing.sessions_completed == 0 {
            session_sr
        } else {
            round_digits(existing.safety_rating * 0.7 + session_sr * 0.3, 2)
        };
        let new_sr = clamp_f32(new_sr, 0.0, 5.0);

        let new_xp = existing.total_xp.wrapping_add(session_xp);
        let new_sessions = existing.sessions_completed + 1;
        let new_laps = existing.total_laps + analysis.valid_laps.len() as i32;
        let new_drive_hours = existing.total_drive_time_hours + analysis.duration_minutes / 60.0;

        // Update personal bests
        let pb_data = match existing.personal_bests_json.as_deref() {
            Some(json) => PersonalBestsData::from_json(json)?,
            None => Some(PersonalBestsData::default()),
        };
        // (`pbData!`: a "null" in the database is a NullReferenceException in the C#)
        let mut pb_data =
            pb_data.ok_or_else(|| StoreError::InvalidOperation("Object reference not set to an instance of an object.".to_string()))?;

        let tracks = pb_data.tracks.get_or_insert_with(Vec::new);
        if !analysis.track.is_empty() && !tracks.contains(&analysis.track) {
            tracks.push(analysis.track.clone());
        }
        let cars = pb_data.cars.get_or_insert_with(Vec::new);
        if !analysis.car.is_empty() && !cars.contains(&analysis.car) {
            cars.push(analysis.car.clone());
        }
        let track_bests = pb_data.track_bests.get_or_insert_with(TrackBests::default);
        if analysis.best_lap_time > 0.0
            && !analysis.track.is_empty()
            && track_bests.get(&analysis.track).is_none_or(|best| analysis.best_lap_time < best)
        {
            track_bests.set(&analysis.track, analysis.best_lap_time);
        }

        let sr_class = get_sr_class(new_sr);
        let xp_level = get_xp_level(new_xp);

        let updated = LocalDriverRatings {
            safety_rating: new_sr,
            safety_class: sr_class.to_string(),
            total_xp: new_xp,
            xp_level: xp_level.to_string(),
            sessions_completed: new_sessions,
            total_laps: new_laps,
            total_drive_time_hours: round_digits(new_drive_hours, 2),
            tracks_driven: pb_data.tracks.as_ref().map_or(0, Vec::len) as i32,
            cars_driven: pb_data.cars.as_ref().map_or(0, Vec::len) as i32,
            personal_bests_json: Some(pb_data.to_json()),
        };

        Self::save_local_driver_ratings(conn,&updated)?;
        Self::save_local_rating_history(conn,session_id, session_sr, session_xp, new_sr, new_xp, xp_level, sr_class)?;

        Ok(updated)
    }

    pub fn get_current_ratings(&self) -> Option<LocalDriverRatings> {
        let read = || Self::read_current(&self.store.create_read_connection()?);
        match read() {
            Ok(ratings) => ratings,
            Err(e) => {
                debug_line(&format!("[RatingCalc] Error reading ratings: {e}"));
                None
            }
        }
    }

    fn read_current(conn:&Connection)->StoreResult<Option<LocalDriverRatings>>{
            query_first(
                conn,
                "SELECT safety_rating, safety_class, total_xp, xp_level, \
                sessions_completed, total_laps, total_drive_time_hours, \
                tracks_driven, cars_driven, personal_bests_json FROM local_driver_ratings LIMIT 1",
                &p! {},
                |r| {
                    Ok(LocalDriverRatings {
                        safety_rating: r.m_float(0)?,
                        safety_class: r.m_string(1)?,
                        total_xp: r.m_int32(2)?,
                        xp_level: r.m_string(3)?,
                        sessions_completed: r.m_int32(4)?,
                        total_laps: r.m_int32(5)?,
                        total_drive_time_hours: r.m_float(6)?,
                        tracks_driven: r.m_int32(7)?,
                        cars_driven: r.m_int32(8)?,
                        personal_bests_json: if r.m_is_null(9)? { None } else { Some(r.m_string(9)?) },
                    })
                },
            )
    }

    pub fn get_rating_history(&self) -> Vec<LocalRatingHistoryEntry> {
        let mut history = Vec::new();
        let read = (|| -> StoreResult<()> {
            let conn = self.store.create_read_connection()?;
            query(
                &conn,
                "SELECT session_id, safety_rating, safety_class, session_sr, \
                xp_earned, total_xp, xp_level, created_at \
                FROM local_rating_history ORDER BY id",
                &p! {},
                |r| {
                    history.push(LocalRatingHistoryEntry {
                        session_id: r.m_int64(0)?,
                        safety_rating: r.m_float(1)?,
                        safety_class: r.m_string(2)?,
                        session_sr: r.m_float(3)?,
                        xp_earned: r.m_int32(4)?,
                        total_xp: r.m_int32(5)?,
                        xp_level: r.m_string(6)?,
                        created_at: if r.m_is_null(7)? { String::new() } else { r.m_string(7)? },
                    });
                    Ok(())
                },
            )
        })();
        if let Err(e) = read {
            debug_line(&format!("[RatingCalc] Error reading history: {e}"));
        }
        history
    }

    fn save_local_driver_ratings(conn:&Connection, ratings: &LocalDriverRatings) -> StoreResult<usize>{
        exec(
                conn,
                "
                INSERT OR REPLACE INTO local_driver_ratings
                (id, safety_rating, safety_class, total_xp, xp_level,
                 sessions_completed, total_laps, total_drive_time_hours,
                 tracks_driven, cars_driven, personal_bests_json, updated_at)
                VALUES (1, @sr, @cls, @xp, @lvl, @sess, @laps, @hrs, @tracks, @cars, @pb, datetime('now'))",
                &p! {
                    "@sr" => ratings.safety_rating,
                    "@cls" => &ratings.safety_class,
                    "@xp" => ratings.total_xp,
                    "@lvl" => &ratings.xp_level,
                    "@sess" => ratings.sessions_completed,
                    "@laps" => ratings.total_laps,
                    "@hrs" => ratings.total_drive_time_hours,
                    "@tracks" => ratings.tracks_driven,
                    "@cars" => ratings.cars_driven,
                    "@pb" => ratings.personal_bests_json.as_ref(),
                },
            )
    }

    #[allow(clippy::too_many_arguments)]
    fn save_local_rating_history(
        conn:&Connection,
        session_id: i64,
        session_sr: f32,
        xp_earned: i32,
        total_sr: f32,
        total_xp: i32,
        xp_level: &str,
        sr_class: &str,
    ) -> StoreResult<usize> {
        exec(
                conn,
                "
                INSERT INTO local_rating_history
                (session_id, safety_rating, safety_class, session_sr, xp_earned, total_xp, xp_level, created_at)
                VALUES (@sid, @sr, @cls, @ssr, @xpe, @xp, @lvl, datetime('now'))",
                &p! {
                    "@sid" => session_id,
                    "@sr" => total_sr,
                    "@cls" => sr_class,
                    "@ssr" => session_sr,
                    "@xpe" => xp_earned,
                    "@xp" => total_xp,
                    "@lvl" => xp_level,
                },
            )
    }
}

pub fn get_sr_class(sr: f32) -> &'static str {
    for (threshold, cls) in SR_CLASSES {
        if sr >= threshold {
            return cls;
        }
    }
    "D"
}

pub fn get_xp_level(xp: i32) -> &'static str {
    let mut level = "Rookie";
    for (threshold, name) in XP_LEVELS {
        if xp >= threshold {
            level = name;
        }
    }
    level
}

// ── Rating Data Models ──────────────────────────────────────────────────────

#[derive(Debug, Clone, PartialEq)]
pub struct LocalDriverRatings {
    pub safety_rating: f32,
    pub safety_class: String,
    pub total_xp: i32,
    pub xp_level: String,
    pub sessions_completed: i32,
    pub total_laps: i32,
    pub total_drive_time_hours: f32,
    pub tracks_driven: i32,
    pub cars_driven: i32,
    pub personal_bests_json: Option<String>,
}

impl Default for LocalDriverRatings {
    fn default() -> Self {
        LocalDriverRatings {
            safety_rating: 3.0,
            safety_class: "B".to_string(),
            total_xp: 0,
            xp_level: "Rookie".to_string(),
            sessions_completed: 0,
            total_laps: 0,
            total_drive_time_hours: 0.0,
            tracks_driven: 0,
            cars_driven: 0,
            personal_bests_json: None,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct LocalRatingHistoryEntry {
    pub session_id: i64,
    pub safety_rating: f32,
    pub safety_class: String,
    pub session_sr: f32,
    pub xp_earned: i32,
    pub total_xp: i32,
    pub xp_level: String,
    pub created_at: String,
}

/// The best lap per track, in the order the tracks were first driven (a C# `Dictionary<string, float>`).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct TrackBests(Vec<(String, f32)>);

impl TrackBests {
    pub fn get(&self, track: &str) -> Option<f32> {
        self.0.iter().find(|(name, _)| name == track).map(|(_, best)| *best)
    }

    pub fn set(&mut self, track: &str, best: f32) {
        match self.0.iter_mut().find(|(name, _)| name == track) {
            Some(entry) => entry.1 = best,
            None => self.0.push((track.to_string(), best)),
        }
    }

    pub fn iter(&self) -> impl Iterator<Item = (&str, f32)> {
        self.0.iter().map(|(name, best)| (name.as_str(), *best))
    }
}

impl Serialize for TrackBests {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        let mut map = serializer.serialize_map(Some(self.0.len()))?;
        for (track, best) in &self.0 {
            map.serialize_entry(track, best)?;
        }
        map.end()
    }
}

impl<'de> Deserialize<'de> for TrackBests {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct BestsVisitor;

        impl<'de> Visitor<'de> for BestsVisitor {
            type Value = TrackBests;

            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("an object of lap times")
            }

            fn visit_map<A: MapAccess<'de>>(self, mut access: A) -> Result<Self::Value, A::Error> {
                let mut bests = TrackBests::default();
                while let Some((track, best)) = access.next_entry::<String, f32>()? {
                    bests.set(&track, best);
                }
                Ok(bests)
            }
        }

        deserializer.deserialize_map(BestsVisitor)
    }
}

fn some_empty<T: Default>() -> Option<T> {
    Some(T::default())
}

/// What the driver has driven: the tracks, the cars and the best lap per track, as JSON in
/// `local_driver_ratings.personal_bests_json` with the C# property names. A list that is `null` in the JSON is `None`;
/// one that is missing is empty.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct PersonalBestsData {
    #[serde(rename = "Tracks", default = "some_empty")]
    pub tracks: Option<Vec<String>>,
    #[serde(rename = "Cars", default = "some_empty")]
    pub cars: Option<Vec<String>>,
    #[serde(rename = "TrackBests", default = "some_empty")]
    pub track_bests: Option<TrackBests>,
}

impl Default for PersonalBestsData {
    fn default() -> Self {
        PersonalBestsData { tracks: Some(Vec::new()), cars: Some(Vec::new()), track_bests: Some(TrackBests::default()) }
    }
}

impl PersonalBestsData {
    /// `JsonSerializer.Deserialize<PersonalBestsData>(json)`: `None` for the JSON `null`.
    pub fn from_json(json: &str) -> StoreResult<Option<PersonalBestsData>> {
        Ok(serde_json::from_str::<Option<PersonalBestsData>>(json)?)
    }

    /// `JsonSerializer.Serialize(this)`.
    pub fn to_json(&self) -> String {
        crate::api::wire::to_json(self).unwrap_or_default()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn classes_and_levels() {
        assert_eq!(get_sr_class(4.5), "S");
        assert_eq!(get_sr_class(4.49), "A");
        assert_eq!(get_sr_class(2.5), "B");
        assert_eq!(get_sr_class(0.0), "D");
        assert_eq!(get_sr_class(-1.0), "D");
        assert_eq!(get_sr_class(f32::NAN), "D");
        assert_eq!(get_xp_level(0), "Rookie");
        assert_eq!(get_xp_level(499), "Rookie");
        assert_eq!(get_xp_level(500), "Amateur");
        assert_eq!(get_xp_level(20000), "Legend");
        assert_eq!(get_xp_level(-5), "Rookie");
    }

    #[test]
    fn the_personal_bests_are_the_json_the_csharp_writes() {
        let mut data = PersonalBestsData::default();
        assert_eq!(data.to_json(), r#"{"Tracks":[],"Cars":[],"TrackBests":{}}"#);
        data.tracks.as_mut().unwrap().push("Spa-Francorchamps".to_string());
        data.cars.as_mut().unwrap().push("Porsche 963 \"LMDh\"".to_string());
        let bests = data.track_bests.as_mut().unwrap();
        bests.set("Spa-Francorchamps", 121.5);
        bests.set("Imola", 95.0);
        bests.set("Spa-Francorchamps", 120.25);
        let json = data.to_json();
        assert_eq!(
            json,
            // (the quote as System.Text.Json writes it: a backslash, u0022)
            r#"{"Tracks":["Spa-Francorchamps"],"Cars":["Porsche 963 QLMDhQ"],"TrackBests":{"Spa-Francorchamps":120.25,"Imola":95}}"#
                .replace('Q', &format!("{}u0022", char::from(92u8)))
        );
        assert_eq!(PersonalBestsData::from_json(&json).unwrap(), Some(data));

        let partial = PersonalBestsData::from_json(r#"{"Tracks":null,"TrackBests":{"B":2,"A":1.5},"More":1}"#).unwrap().unwrap();
        assert_eq!(partial.tracks, None);
        assert_eq!(partial.cars, Some(Vec::new()));
        assert_eq!(partial.track_bests.unwrap().iter().collect::<Vec<_>>(), [("B", 2.0), ("A", 1.5)]);
        assert_eq!(PersonalBestsData::from_json("null").unwrap(), None);
        assert!(PersonalBestsData::from_json("{").is_err());
    }
}
