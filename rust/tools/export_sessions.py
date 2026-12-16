"""Exports sessions from the local telemetry database to the text file `pitcrew-rust delta-sim` replays.

    python export_sessions.py --db <telemetry.db> --list             the sessions with the most saved laps
    python export_sessions.py --db <telemetry.db> --out <file> <session id> [...]

The database is opened read-only. Values go out as SQLite has them (doubles); the reader narrows them to float the
way the C# tool does when it reads the same columns.
"""
import argparse
import re
import sqlite3
import sys
from datetime import datetime, timezone

STAMP = re.compile(r"^(\d{4}-\d\d-\d\d)[T ](\d\d:\d\d:\d\d)(?:\.(\d+))?")


def unix(stamp: str) -> float:
    """A stored round-trip timestamp (seven decimals, with or without Z) as seconds since 1970."""
    m = STAMP.match(stamp)
    if not m:
        raise ValueError(f"timestamp {stamp!r}")
    whole = datetime.strptime(f"{m.group(1)} {m.group(2)}", "%Y-%m-%d %H:%M:%S").replace(tzinfo=timezone.utc)
    return whole.timestamp() + (float("0." + m.group(3)) if m.group(3) else 0.0)


def clean(text) -> str:
    return (text or "").replace("\t", " ").replace("\n", " ")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--db", required=True)
    parser.add_argument("--out")
    parser.add_argument("--list", action="store_true")
    parser.add_argument("ids", nargs="*", type=int)
    args = parser.parse_args()

    conn = sqlite3.connect(f"file:{args.db}?mode=ro", uri=True)
    if args.list:
        rows = conn.execute(
            "select s.id, coalesce(s.game_name, ''), s.track, s.car, s.track_length, count(l.id) "
            "from sessions s join lap_times l on l.session_id = s.id group by s.id order by count(l.id) desc limit 40"
        )
        for row in rows:
            print("\t".join(str(v) for v in row))
        return 0
    if not args.out or not args.ids:
        parser.error("--out and at least one session id")

    with open(args.out, "w", encoding="utf-8", newline="\n") as out:
        for session in args.ids:
            row = conn.execute(
                "select track, car, coalesce(game_name, ''), track_length from sessions where id = ?", (session,)
            ).fetchone()
            if row is None:
                print(f"session {session}: not found", file=sys.stderr)
                continue
            track, car, game, length = row
            out.write(f"S\t{session}\t{length!r}\t{clean(game)}\t{clean(track)}\t{clean(car)}\n")
            for number, time, valid, stamp in conn.execute(
                "select lap_number, lap_time, valid, timestamp from lap_times where session_id = ? order by id", (session,)
            ):
                out.write(f"L\t{number}\t{time!r}\t{1 if valid else 0}\t{unix(stamp)!r}\n")
            frames = 0
            for lap, distance, time, stamp in conn.execute(
                "select lap, lap_distance, lap_time, timestamp from telemetry where session_id = ? order by timestamp, id",
                (session,),
            ):
                out.write(f"F\t{lap}\t{distance!r}\t{time!r}\t{unix(stamp)!r}\n")
                frames += 1
            print(f"session {session}: {frames} frames", file=sys.stderr)
    return 0


if __name__ == "__main__":
    sys.exit(main())
