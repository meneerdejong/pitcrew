"""
How good is Carlo's fuel estimate, on the line where he has to use it?

After every driven lap: what could be known at that moment (Carlo's FuelModel, and simple alternatives that only use earlier laps)
against what the next laps of the same stint really burned. Laps come from the frames (cut at the finish line), not from the lap
column, which can stay on one number for several laps.

Over the archive (read only, DuckDB), on the machine that holds it. The report has totals per sim only: no names, session ids or
frames. Standard library and duckdb.

    python tools/carlo-sim/fuel_eval.py --root <Archive> --out <folder>
"""
from __future__ import annotations

import argparse
import collections
import json
import os
import random
import statistics
import sys
from dataclasses import dataclass, field

HORIZON = 5                 # the laps ahead that are compared, the stretch a fuel call is about
MAX_GAP_S = 5.0             # a hole in the frames this long is a menu or a pause, not driving
EDGE = 0.05                 # a whole lap starts within this share of the track from the line, and ends as close to it
MAX_FUEL_RISE_L = 0.1       # more than this inside a lap is a refuel or a reset
MIN_L, MAX_L = 0.05, 20.0   # FuelModel's bounds of a real lap
SPIKE_FACTOR = 1.5          # a lap this far above the middle of the window (FuelModel)
BOOTSTRAP = 2000
SEED = 88

METHODS = ('carlo', 'carlo_guard', 'last', 'mean3', 'mean5', 'median5', 'median_all', 'personal')


class CarloFuel:
    """PitCrew.Core/FuelModel.cs line by line, with the restart RaceEngineer.Update does around it. tools/carlo-sim --fuel-trace
    prints the C# values, to compare."""

    def __init__(self, race: bool, guard: bool = False):
        self.race = race
        self.guard = guard                  # FuelModel's lone-spike guard
        self.history = 0.0
        self.reset()

    def reset(self):
        self.per_lap: list[float] = []
        self.all_laps: list[float] = []
        self.last_laps = -1
        self.last_fuel = -1.0
        self.dirty = False

    @property
    def has_estimate(self) -> bool:
        return len(self.per_lap) >= 1 and statistics.fmean(self.per_lap) > MIN_L

    def median(self) -> float:
        if len(self.all_laps) < 3:
            return statistics.fmean(self.per_lap) if self.per_lap else 0.0
        s = sorted(self.all_laps)
        return s[len(s) // 2]

    def estimate(self) -> float:
        """RaceEngineer.LitresPerLap: this session's laps, else what the session before the restart measured."""
        if self.has_estimate:
            return self.recent_mean() if self.race else self.median()
        return self.history

    def recent_mean(self) -> float:
        """The mean of the window. With the guard one lap far above the others does not count: two laps like it are a real change."""
        values = self.per_lap
        if self.guard and len(values) >= 3:
            middle = sorted(values)[len(values) // 2]
            high = [v for v in values if v > SPIKE_FACTOR * middle]
            if len(high) == 1:
                values = [v for v in values if v <= SPIKE_FACTOR * middle]
        return statistics.fmean(values)

    def update(self, fuel: float, laps: int, in_pit: bool):
        if self.last_laps < 0:
            self.last_laps, self.last_fuel, self.dirty = laps, fuel, True
            return
        if in_pit:
            self.dirty = True
        if fuel > self.last_fuel + 1.0 or laps < self.last_laps:
            self.last_fuel, self.last_laps, self.dirty = fuel, laps, True
            return
        if laps > self.last_laps:
            used = self.last_fuel - fuel
            whole = not self.dirty and laps == self.last_laps + 1
            self.dirty = in_pit
            if whole and MIN_L < used < MAX_L:
                self.per_lap.append(used)
                del self.per_lap[:-5]
                self.all_laps.append(used)
            self.last_fuel, self.last_laps = fuel, laps


@dataclass
class Lap:
    """A driven lap, and what Carlo's model knew at the line that ended it."""
    used: float | None          # litres, None when this lap is not a whole clean lap
    stint: int                  # laps of one stint: no pit, no refuel, no hole between them
    carlo: float = 0.0
    carlo_guard: float = 0.0


def driven_laps(frames: list[tuple], capacity: float, length: float, race: bool) -> list[Lap]:
    """frames = (seconds, lap, lap_distance in metres, fuel 0..1, pit_mode), in driven order."""
    carlo = CarloFuel(race)
    guarded = CarloFuel(race, guard=True)
    laps: list[Lap] = []
    half = length * 0.5
    edge = length * EDGE
    start = None
    stint = 0
    prev = None
    glitch_since = None
    last_lap_seen = -1
    last_fuel = 0.0

    def close(first, last, clean):
        used = first[3] * capacity - last[3] * capacity
        whole = clean and first[2] <= edge and last[2] >= length - edge and MIN_L < used < MAX_L
        laps.append(Lap(used if whole else None, stint, carlo.estimate(), guarded.estimate()))

    clean = True
    for f in frames:
        secs, lap, d, level, pit = f
        litres = level * capacity
        # RaceEngineer.Update: a tank at zero or a lap counter going back is a hiccup; three seconds of it is a restart
        hiccup = (litres < 0.05 and last_fuel > 2.0) or (last_lap_seen > 0 and lap < last_lap_seen)
        if hiccup:
            if glitch_since is None:
                glitch_since = secs
            if secs - glitch_since < 3.0:
                prev = f
                continue
            for model in (carlo, guarded):
                if model.has_estimate:
                    model.history = model.median()
                model.reset()
            last_lap_seen = -1
        glitch_since = None
        carlo.update(litres, lap, pit != 0)
        guarded.update(litres, lap, pit != 0)
        last_lap_seen = lap
        last_fuel = litres

        if prev is not None and start is not None:
            hole = secs - prev[0] > MAX_GAP_S
            refuel = (level - prev[3]) * capacity > MAX_FUEL_RISE_L
            if hole or refuel:
                clean = False
                stint += 1
            if d < prev[2] - half:
                close(start, prev, clean and not hole)
                start, clean = None, True
        if start is None:
            start = f
            clean = True
        if pit != 0:
            if clean:
                stint += 1
            clean = False
        prev = f
    if start is not None and prev is not None:
        close(start, prev, False)
    return laps


def candidates(known: list[float]) -> dict[str, float]:
    """The simple estimates from whole clean laps before the decision."""
    out = {'last': known[-1], 'mean3': statistics.fmean(known[-3:]), 'mean5': statistics.fmean(known[-5:]),
           'median5': statistics.median(known[-5:]), 'median_all': statistics.median(known)}
    return out


def decisions(laps: list[Lap], horizon: int = HORIZON, personal: float = 0.0) -> list[dict]:
    """At the end of each lap whose next `horizon` laps are all whole and in the same stint: the estimates against what they burned.
    The first lap of a stint is left out of what is known (a standing start or the lap out of the pits), as Carlo leaves it out.
    `personal`: what this driver measured with this car on this track in an earlier session (0: nothing)."""
    out = []
    known: list[float] = []
    seen_stints: set[int] = set()
    for i, lap in enumerate(laps):
        first = lap.stint not in seen_stints
        seen_stints.add(lap.stint)
        if lap.used is not None and not first:
            known.append(lap.used)
        ahead = laps[i + 1:i + 1 + horizon]
        if len(ahead) < horizon or any(a.used is None or a.stint != lap.stint for a in ahead):
            continue
        actual = statistics.fmean(a.used for a in ahead)
        row = {'actual': actual, 'known': len(known)}
        if lap.carlo > 0:
            row['carlo'] = lap.carlo
        if lap.carlo_guard > 0:
            row['carlo_guard'] = lap.carlo_guard
        if known:
            row.update(candidates(known))
        if personal > 0:
            row['personal'] = personal
        out.append(row)
    return out


@dataclass
class Group:
    decisions: int = 0
    sessions: set = field(default_factory=set)
    drivers: set = field(default_factory=set)
    # driver -> one {method: error in %, signed} per decision
    errors: dict = field(default_factory=lambda: collections.defaultdict(list))


def add(group: Group, session: int, driver: int, row: dict):
    group.decisions += 1
    group.sessions.add(session)
    group.drivers.add(driver)
    group.errors[driver].append({m: (row[m] - row['actual']) / row['actual'] * 100 for m in METHODS if m in row})


def bootstrap_gain(group: Group, method: str, rounds: int = BOOTSTRAP, seed: int = SEED):
    """Carlo's mean absolute error minus the method's, per driver, on the decisions where both have an estimate: positive is better
    than Carlo. Resampled over drivers, so one busy driver is one driver."""
    gains = []
    for rows in group.errors.values():
        pairs = [(r['carlo'], r[method]) for r in rows if 'carlo' in r and method in r]
        if pairs:
            gains.append(statistics.fmean(abs(a) - abs(b) for a, b in pairs))
    if len(gains) < 5:
        return None
    rng = random.Random(seed)
    means = sorted(statistics.fmean(rng.choices(gains, k=len(gains))) for _ in range(rounds))
    return round(statistics.fmean(gains), 3), round(means[int(rounds * .025)], 3), round(means[int(rounds * .975)], 3), len(gains)


def summarise(group: Group) -> dict:
    out = {'decisions': group.decisions, 'sessions': len(group.sessions), 'drivers': len(group.drivers), 'methods': {}}
    for m in METHODS:
        driver_mae, all_abs, signed = [], [], []
        for rows in group.errors.values():
            values = [r[m] for r in rows if m in r]
            if values:
                driver_mae.append(statistics.fmean(abs(x) for x in values))
                all_abs += [abs(x) for x in values]
                signed += values
        if not all_abs:
            continue
        all_abs.sort()
        out['methods'][m] = {
            'n': len(all_abs), 'mae_per_driver_median': round(statistics.median(driver_mae), 2),
            'p50_abs': round(all_abs[len(all_abs) // 2], 2), 'p90_abs': round(all_abs[int(len(all_abs) * .9)], 2),
            'bias': round(statistics.fmean(signed), 2),
            'under_2pct': round(sum(1 for x in signed if x < -2) / len(signed) * 100, 1),
            'under_5pct': round(sum(1 for x in signed if x < -5) / len(signed) * 100, 1),
            'under_15': sum(1 for x in signed if x <= -15), 'over_15': sum(1 for x in signed if x >= 15),
            'over_50': sum(1 for x in signed if x >= 50), 'mean_abs': round(statistics.fmean(all_abs), 2)}
        if m != 'carlo':
            out['methods'][m]['gain_vs_carlo'] = bootstrap_gain(group, m)
    return out


def bucket(known: int) -> str:
    return '1' if known <= 1 else '2' if known == 2 else '3-4' if known <= 4 else '5+'


def table(root: str, name: str) -> str:
    return os.path.join(root, 'tables', name + '.parquet').replace(os.sep, '/')


def run(root: str, out_dir: str, games: list[str] | None = None, limit: int = 0, log=print) -> dict:
    import duckdb
    with open(os.path.join(root, 'state.json'), encoding='utf-8') as fh:
        state = json.load(fh)
    paths = {int(k): v['path'] for k, v in state['sessions'].items() if v.get('frames') and v.get('path')}
    con = duckdb.connect()
    rows = con.execute(f'''
        SELECT s.id, s.user_id, coalesce(s.game_name, ''), s.session_type, coalesce(s.track_length, 0), coalesce(s.setup_fuel_capacity, 0),
               coalesce(s.track_name, '') || '/' || coalesce(s.track_variation, '') || '/' || coalesce(s.car_name, ''),
               (SELECT count(*) FROM read_parquet('{table(root, 'lap_times')}') l WHERE l.session_id = s.id AND l.valid = 1 AND l.lap_time > 0 AND l.suspect IS NULL) n
        FROM read_parquet('{table(root, 'sessions')}') s
        WHERE s.session_type IN ('Practice','Qualify','Qualifying','Race','TimeAttack','TimeTrial','Test') ORDER BY s.id''').fetchall()
    inventory: dict = collections.defaultdict(collections.Counter)
    groups: dict[tuple, Group] = collections.defaultdict(Group)
    done = 0
    earlier: dict[tuple, float] = {}        # (driver, game, combination) -> median of the last session, in id (driven) order
    for sid, uid, game, typ, length, capacity, combo, valid in rows:
        if games and game not in games:
            continue
        inv = inventory[game]
        inv['sessions'] += 1
        if valid < 5:
            inv['under_5_valid_laps'] += 1
            continue
        if sid not in paths:
            inv['no_telemetry_file'] += 1
            continue
        if capacity <= 0:
            inv['no_capacity'] += 1
            continue
        if length <= 100:
            inv['no_track_length'] += 1
            continue
        f = os.path.join(root, paths[sid]).replace(os.sep, '/')
        frames = con.execute('''SELECT epoch(timestamp), lap, lap_distance, fuel_level, coalesce(pit_mode, 0) FROM read_parquet($f)
                                WHERE lap_distance >= 0 AND fuel_level IS NOT NULL AND lap IS NOT NULL ORDER BY timestamp, id''', {'f': f}).fetchall()
        if not frames:
            inv['no_fuel_frames'] += 1
            continue
        levels = [x[3] for x in frames]
        if (max(levels) - min(levels)) * capacity < 0.1:
            inv['fuel_does_not_move'] += 1
            continue
        race = typ == 'Race'
        laps = driven_laps(frames, capacity, length, race)
        key_earlier = (uid, game, combo)
        rows_out = decisions(laps, personal=earlier.get(key_earlier, 0.0))
        whole = [x.used for x in laps if x.used is not None]
        inv['whole_clean_laps'] += len(whole)
        inv['driven_laps'] += len(laps)
        if len(whole) >= 3:
            earlier[key_earlier] = statistics.median(whole)
        if not rows_out:
            inv['no_stint_of_horizon'] += 1
            continue
        inv['usable_sessions'] += 1
        for row in rows_out:
            key = (game, 'race' if race else 'practice')
            add(groups[key], sid, uid, row)
            add(groups[key + (bucket(row['known']),)], sid, uid, row)
            inv['decisions'] += 1
            inv['carlo_has_estimate'] += 1 if 'carlo' in row else 0
        done += 1
        if done % 200 == 0:
            log(f'{done} sessies')
        if limit and done >= limit:
            break
    report = {'horizon_laps': HORIZON, 'inventory': {g: dict(v) for g, v in inventory.items()},
              'groups': {' / '.join(k): summarise(g) for k, g in sorted(groups.items())}}
    os.makedirs(out_dir, exist_ok=True)
    with open(os.path.join(out_dir, 'carlo-fuel-eval.json'), 'w', encoding='utf-8') as fh:
        json.dump(report, fh, indent=1)
    return report


SIGNALS = {'fuel_level': .001, 'tyre_wear_fl': .001, 'tyre_wear_rr': .001, 'tyre_temp_fl': 1, 'tyre_temp_rr': 1, 'brake_temp_fl': 1, 'track_temp': .1,
           'water_temp': 1, 'rain_density': .001, 'pit_mode': .5, 'position': .5, 'lap_time': 1, 'lap_invalidated': .5}


def signals(root: str, out_dir: str, per_game: int = 40, seed: int = SEED) -> dict:
    """Per sim, on a fixed random sample of sessions with at least 5 valid laps: in how many sessions each column is present, not
    all zero, and really moves. Present and moving is not the same as correct: it says what is worth checking, not what is true."""
    import duckdb
    with open(os.path.join(root, 'state.json'), encoding='utf-8') as fh:
        state = json.load(fh)
    paths = {int(k): v['path'] for k, v in state['sessions'].items() if v.get('frames') and v.get('path')}
    con = duckdb.connect()
    rows = con.execute(f'''SELECT s.id, coalesce(s.game_name, '') FROM read_parquet('{table(root, 'sessions')}') s
        WHERE (SELECT count(*) FROM read_parquet('{table(root, 'lap_times')}') l WHERE l.session_id = s.id AND l.valid = 1 AND l.lap_time > 0 AND l.suspect IS NULL) >= 5
        ORDER BY s.id''').fetchall()
    by_game = collections.defaultdict(list)
    for sid, game in rows:
        if sid in paths:
            by_game[game].append(sid)
    rng = random.Random(seed)
    out: dict = {}
    for game, sids in sorted(by_game.items()):
        sample = sorted(rng.sample(sids, min(per_game, len(sids))))
        counts = collections.defaultdict(collections.Counter)
        for sid in sample:
            f = os.path.join(root, paths[sid]).replace(os.sep, '/')
            have = {c[0] for c in con.execute('SELECT * FROM read_parquet($f) LIMIT 0', {'f': f}).description}
            for col, eps in SIGNALS.items():
                if col not in have:
                    counts[col]['missing'] += 1
                    continue
                lo, hi, nonzero, total = con.execute(f'SELECT min({col}), max({col}), count(*) FILTER ({col} <> 0), count(*) FROM read_parquet($f)', {'f': f}).fetchone()
                if lo is None:
                    counts[col]['null'] += 1
                elif not nonzero:
                    counts[col]['all_zero'] += 1
                elif float(hi) - float(lo) < eps:
                    counts[col]['flat'] += 1
                else:
                    counts[col]['moves'] += 1
        out[game] = {'sessions_sampled': len(sample), 'of': len(sids), 'columns': {c: dict(v) for c, v in counts.items()}}
    os.makedirs(out_dir, exist_ok=True)
    with open(os.path.join(out_dir, 'carlo-signals.json'), 'w', encoding='utf-8') as fh:
        json.dump(out, fh, indent=1)
    return out


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument('--root', required=True)
    ap.add_argument('--out', required=True)
    ap.add_argument('--game', action='append')
    ap.add_argument('--limit', type=int, default=0)
    ap.add_argument('--signals', action='store_true', help='which columns are present and move, per sim')
    a = ap.parse_args()
    if a.signals:
        print(json.dumps(signals(a.root, a.out), indent=1))
        return 0
    report = run(a.root, a.out, a.game, a.limit)
    print(json.dumps(report['inventory'], indent=1))
    return 0


if __name__ == '__main__':
    sys.exit(main())
