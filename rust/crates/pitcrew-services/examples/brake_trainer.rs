//! Offline subset of tools/corner-coach-sim. Run from rust/ with
//! cargo run -p pitcrew-services --example brake_trainer -- 42 --db telemetry.db --brake-trainer out.csv
//! Optional: --saved-map and --history auto|none|12,13 (default auto). Use a new CSV path.
//! A session with no confirmed corners or usable braking traces produces only the header.
use pitcrew_core::coaching::{
    BrakeTrainer, CarLimits, CoachMessage, CoachMode, CoachReplay, CoachSample, CornerCoach,
    CornerCoachOutput, CueWord, SessionTrace, TrackCornerMap, TrackSurface,
};
use rusqlite::{params, Connection, OpenFlags, OptionalExtension, Statement};
use std::collections::HashMap;
use std::error::Error;
use std::io::{BufWriter, Write};
use std::path::Path;

type Result<T> = std::result::Result<T, Box<dyn Error>>;
const USAGE: &str = "brake_trainer <session-id> --db <file.db> --brake-trainer <new.csv> [--history auto|none|12,13] [--saved-map]";

fn main() -> Result<()> {
    let mut args = std::env::args_os().skip(1);
    let id = args.next().ok_or(USAGE)?;
    if id == "--help" || id == "-h" {
        println!("{USAGE}");
        return Ok(());
    }
    let id = id.to_str().ok_or(USAGE)?.parse()?;
    let (mut db, mut output, mut history, mut saved) = (None, None, "auto".into(), false);
    while let Some(flag) = args.next() {
        match flag.to_str() {
            Some("--db") => db = Some(args.next().ok_or(USAGE)?),
            Some("--brake-trainer") => output = Some(args.next().ok_or(USAGE)?),
            Some("--history") => history = args.next().ok_or(USAGE)?,
            Some("--saved-map") => saved = true,
            _ => return Err(USAGE.into()),
        }
    }
    let db = Connection::open_with_flags(db.ok_or(USAGE)?, OpenFlags::SQLITE_OPEN_READ_ONLY)?;
    let output = output.ok_or(USAGE)?;
    let history = history.to_str().ok_or(USAGE)?;
    if output == "-" {
        // With "-" the C# simulator runs the trainer without writing a file.
        return replay(&db, id, history, saved, &mut std::io::sink());
    }
    let mut tmp = tempfile::NamedTempFile::new_in(Path::new(&output).parent().ok_or(USAGE)?)?;
    let mut out = BufWriter::new(&mut tmp);
    replay(&db, id, history, saved, &mut out)?;
    out.flush()?;
    drop(out);
    tmp.persist_noclobber(output)?;
    Ok(())
}

struct Silent;
impl CornerCoachOutput for Silent {
    fn estimate(&mut self, _: &CoachMessage) -> f32 {
        4.0
    }
    fn prepare(&mut self, _: &CoachMessage) {}
    fn say(&mut self, _: &CoachMessage) {}
    fn cue(&mut self, _: CueWord) {}
    fn cue_window(&mut self, _: bool) {}
    fn map_ready(&mut self, _: &TrackCornerMap) {}
    fn log(&mut self, _: &str) {}
}

fn samples(db: &Connection) -> rusqlite::Result<Statement<'_>> {
    // Older recordings have neither terrain nor local acceleration.
    let schema = db.prepare("SELECT * FROM telemetry LIMIT 0")?;
    let extra = [
        "terrain_fl",
        "terrain_fr",
        "terrain_rl",
        "terrain_rr",
        "local_accel_x",
        "local_accel_z",
        "local_accel_y",
    ]
    .map(|name| {
        if schema.column_index(name).is_ok() {
            name
        } else {
            "NULL"
        }
    })
    .join(",");
    db.prepare(&format!("SELECT lap,lap_distance,lap_time,speed,throttle,brake,steering,gear,
        world_pos_x,world_pos_z,lap_invalidated,pit_mode,{extra} FROM telemetry WHERE session_id=? ORDER BY id"))
}

fn sample(r: &rusqlite::Row<'_>) -> rusqlite::Result<(i32, CoachSample)> {
    let f = |i: usize, default| r.get::<_, Option<f32>>(i).map(|v| v.unwrap_or(default));
    let n = |i: usize| r.get::<_, Option<i32>>(i).map(Option::unwrap_or_default);
    let terrain = [n(12)?, n(13)?, n(14)?, n(15)?].map(|x| x.max(0) as u32);
    Ok((
        n(0)?,
        CoachSample {
            off_track: TrackSurface::is_off(&terrain),
            wide: TrackSurface::is_wide(&terrain),
            lat_accel: f(16, f32::NAN)?,
            lon_accel: f(17, f32::NAN)?,
            vert_accel: f(18, f32::NAN)?,
            ..CoachSample::new(
                f(1, -1.0)?,
                f(2, -1.0)?,
                f(3, 0.0)?,
                f(4, 0.0)?,
                f(5, 0.0)?,
                f(6, 0.0)?,
                n(7)?,
                f(8, 0.0)?,
                f(9, 0.0)?,
                n(10)? != 0,
                n(11)? != 0,
            )
        },
    ))
}

fn replay(
    db: &Connection,
    id: i32,
    history: &str,
    saved: bool,
    out: &mut impl Write,
) -> Result<()> {
    let (track, variation, car, kind, game, length, class) = db.query_row(
        "SELECT track,ifnull(track_variation,''),car,session_type,ifnull(game_name,''),
                ifnull(track_length,0),ifnull(car_class,'') FROM sessions WHERE id=?",
        [id],
        |r| {
            let text = |i: usize| r.get::<_, String>(i);
            Ok((
                text(0)?,
                text(1)?,
                text(2)?,
                text(3)?,
                text(4)?,
                r.get::<_, f32>(5)?,
                text(6)?,
            ))
        },
    )?;
    writeln!(
        out,
        "lap,distance,phase,turn,source,pressure,target,low,high,next,progress,score,time"
    )?;
    // CornerCoach cannot create a trace for a session without circuit data.
    if !length.is_finite() || length < 500.0 {
        return Ok(());
    }
    let ids: Vec<i32> = match history {
        "none" => vec![],
        "auto" => db
            .prepare(
                "SELECT id FROM sessions WHERE track=? AND ifnull(track_variation,'')=?
            AND car=? AND ifnull(game_name,'')=? AND id<? ORDER BY id DESC LIMIT 10",
            )?
            .query_map(params![track, variation, car, game, id], |r| r.get(0))?
            .collect::<rusqlite::Result<_>>()?,
        _ => history
            .split(',')
            .map(str::parse)
            .collect::<std::result::Result<_, _>>()?,
    };
    let mut rows = samples(db)?;
    let mut prior = Vec::new();
    for previous in ids {
        let mut trace = SessionTrace::new(length);
        for row in rows.query_map([previous], sample)? {
            trace.add(&row?.1);
        }
        prior.push((previous, trace));
    }
    let mut map = None;
    if saved {
        map = db
            .query_row(
                "SELECT map_json FROM coach_track_maps WHERE game=? AND track=? AND variation=?",
                params![game, track, variation],
                |r| r.get::<_, String>(0),
            )
            .optional()?
            .and_then(|s| TrackCornerMap::from_json(&s));
    }
    let map = map.or_else(|| {
        prior
            .iter()
            .filter_map(|(_, trace)| CoachReplay::fastest_clean_lap(trace))
            .min_by(|a, b| a.1.total_cmp(&b.1))
            .and_then(|(lap, _)| TrackCornerMap::build(&lap, length))
    });
    let mode = match kind.as_str() {
        "Race" | "FormationLap" => CoachMode::Race,
        _ => CoachMode::Technique,
    };
    let mut coach = CornerCoach::new(Silent);
    coach.set_track_name(&track);
    coach.set_track_variation(&variation);
    coach.start_session(length, map, mode, None);
    coach.car_limit = CarLimits::find(&game, &car, &class);
    let mut laps = Vec::new();
    for (previous, trace) in prior {
        let source = format!("history:{previous}");
        if let Some(map) = coach.map() {
            let runs = CoachReplay::measure_all(&trace, map, &source);
            coach.add_history(CoachReplay::top_per_turn(runs, 3));
        }
        laps.extend(CoachReplay::grid_laps(&trace, &source));
    }
    coach.add_history_laps(laps);
    let times: HashMap<i32, (f32, bool)> = db
        .prepare("SELECT lap_number,lap_time,valid FROM lap_times WHERE session_id=?")?
        .query_map([id], |r| Ok((r.get(0)?, (r.get(1)?, r.get(2)?))))?
        .collect::<rusqlite::Result<_>>()?;
    let (mut last, mut best) = (-1, f32::MAX);
    let mut trainer = BrakeTrainer::default();
    for row in rows.query_map([id], sample)? {
        let (lap, s) = row?;
        if lap > 0 && lap - 1 == last {
            if let Some(&(time, valid)) = times.get(&lap) {
                let pb = valid && time < best;
                if pb {
                    best = time;
                }
                coach.on_lap_time(time, valid, pb);
            }
        }
        last = lap;
        coach.update(&s, false, None);
        coach.take_events();
        if s.in_pit {
            continue;
        }
        let Some(trace) = coach.trace() else { continue };
        // Both counters belong to the unrolled trace. The game's lap clock can reset or disappear.
        let (lap, time) = (trace.lap_index(), trace.latest_time());
        if let Some(m) = trainer.update(&mut coach, s.lap_distance, s.speed, s.brake, time) {
            writeln!(
                out,
                "{lap},{:.1},{:?},{},{:?},{:.3},{:.3},{:.3},{:.3},{:.3},{:.3},{:.3},{time:.3}",
                s.lap_distance,
                m.phase,
                m.turn,
                m.source,
                m.pressure,
                m.target,
                m.low,
                m.high,
                m.next,
                m.progress,
                m.score
            )?;
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use pitcrew_core::coaching::TrackTurn;

    #[test]
    fn matches_corner_coach_sim_on_the_storage_fixture() -> Result<()> {
        // C# cb6c8df, session 1 with --history auto and no saved map.
        // A read-only SQLite connection may still create WAL sidecars.
        let temp = tempfile::tempdir()?;
        let path = temp.path().join("telemetry.db");
        let fixture =
            Path::new(env!("CARGO_MANIFEST_DIR")).join("src/storage/testdata/telemetry.db");
        std::fs::copy(fixture, &path)?;
        let db = Connection::open_with_flags(path, OpenFlags::SQLITE_OPEN_READ_ONLY)?;
        let mut bytes = Vec::new();
        replay(&db, 1, "auto", false, &mut bytes)?;
        let csv = String::from_utf8(bytes)?;
        assert_eq!(csv.lines().count(), 20);
        assert_eq!(
            csv.lines().nth(3),
            Some("4,87.5,Braking,2,Own,0.500,0.498,0.438,0.558,0.254,0.411,1.000,123.336")
        );
        let mut index_only = Vec::new();
        replay(&db, 6, "auto", false, &mut index_only)?;
        assert_eq!(String::from_utf8(index_only)?.lines().count(), 1);
        Ok(())
    }

    #[test]
    fn trainer_exports_trace_time_across_laps_and_excludes_pits() -> Result<()> {
        let db = Connection::open_in_memory()?;
        // A 2 km track with a braking zone every kilometre, and no optional telemetry columns.
        db.execute_batch("
            CREATE TABLE sessions(id,track,track_variation,car,session_type,game_name,track_length,car_class);
            INSERT INTO sessions VALUES (1,'Loop','','GT','Practice','Test',2000,'GT'),(2,'Loop','','GT','Practice','Test',2000,'GT');
            CREATE TABLE coach_track_maps(game,track,variation,map_json);
            CREATE TABLE lap_times(session_id,lap_number,lap_time,valid);
            INSERT INTO lap_times VALUES(2,8,50,1);
            CREATE TABLE telemetry(id,session_id,lap,lap_distance,lap_time,speed,throttle,brake,steering,gear,
                world_pos_x,world_pos_z,lap_invalidated,pit_mode);
            WITH RECURSIVE meters(d) AS (SELECT 0 UNION ALL SELECT d+2 FROM meters WHERE d<7998)
            INSERT INTO telemetry SELECT d,id,7+d/2000,d%2000,(d%2000)/40.0,
                20+min(20,abs(d%1000-440)*0.2),
                d%1000 NOT BETWEEN 300 AND 439, 0.9*(d%1000 BETWEEN 300 AND 425),
                0.4*(d%1000 BETWEEN 390 AND 480),3,0,0,0,(id=2 AND d=324)
                FROM meters,sessions WHERE id=1 OR d<4000;")?;
        let map = TrackCornerMap {
            track_length: 2000.0,
            turns: [0.0, 1000.0]
                .into_iter()
                .enumerate()
                .map(|(i, d)| TrackTurn {
                    number: i as i32 + 1,
                    segment_start: d + 300.0,
                    start: d + 400.0,
                    apex: d + 440.0,
                    end: d + 480.0,
                    angle_deg: 90.0,
                    braked: true,
                    ..Default::default()
                })
                .collect(),
            ..Default::default()
        };
        db.execute(
            "INSERT INTO coach_track_maps VALUES('Test','Loop','',?)",
            [map.to_json()],
        )?;
        let mut bytes = Vec::new();
        replay(&db, 2, "auto", true, &mut bytes)?;
        let csv = String::from_utf8(bytes)?;
        let mut lines = csv.lines();
        assert_eq!(
            lines.next(),
            Some(
                "lap,distance,phase,turn,source,pressure,target,low,high,next,progress,score,time"
            )
        );
        let rows: Vec<_> = lines.filter(|line| line.contains(",320.0,")).collect();
        assert_eq!(
            rows.len(),
            2,
            "{:?}",
            csv.lines().take(6).collect::<Vec<_>>()
        );
        for (row, lap, time) in [(rows[0], "0", "8.000"), (rows[1], "1", "58.000")] {
            let fields: Vec<_> = row.split(',').collect();
            assert_eq!(fields.len(), 13);
            assert_eq!(
                &fields[..6],
                &[lap, "320.0", "Braking", "1", "Own", "0.900"]
            );
            assert_eq!(fields[12], time);
        }
        assert!(!csv.contains("0,324.0,"));
        assert!(csv.contains("1,324.0,"));
        assert!(csv.contains(",Approach,") && csv.contains(",Result,"));
        Ok(())
    }
}
