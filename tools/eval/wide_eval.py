"""Wide eval: every session with 3+ laps (and more than 2000 telemetry rows) in a database, through the real engine, the eval
rules on each. Slower than eval.py (the owner's 88 sessions take about six minutes) and meant for a change that may touch any
session; eval.py's set stays the quick check.

    python tools/eval/wide_eval.py <out dir> [--db path] [--ids 1,2,3] [--extra "--mode technique"] [--jobs 4]

Set PITCREW_LOG_DIR to a scratch folder first, as for every replay; with --jobs each replay gets its own folder under it.
"""
import json
import os
import sqlite3
import subprocess
import sys
from collections import Counter
from concurrent.futures import ThreadPoolExecutor

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import eval as ev  # noqa: E402

out = sys.argv[1]
db = sys.argv[sys.argv.index('--db') + 1] if '--db' in sys.argv else os.path.expandvars(
    r'%LOCALAPPDATA%\PitCrew\Users\André de Jong\Data\telemetry.db')
extra = sys.argv[sys.argv.index('--extra') + 1].split() if '--extra' in sys.argv else []
jobs = int(sys.argv[sys.argv.index('--jobs') + 1]) if '--jobs' in sys.argv else 1
os.makedirs(out, exist_ok=True)
c = sqlite3.connect(f'file:{db}?mode=ro', uri=True)
if '--ids' in sys.argv:
    ids = [int(x) for x in sys.argv[sys.argv.index('--ids') + 1].split(',')]
else:
    ids = [r[0] for r in c.execute("""SELECT s.id FROM sessions s WHERE IFNULL(s.game_name,'') IN ('Automobilista 2','Assetto Corsa','Le Mans Ultimate')
        AND (SELECT COUNT(*) FROM lap_times l WHERE l.session_id = s.id) >= 3
        AND (SELECT COUNT(*) FROM telemetry t WHERE t.session_id = s.id) > 2000 ORDER BY s.id""")]
print(len(ids), 'sessions', flush=True)
totals = Counter()
problems_by_rule = Counter()
all_problems = []


def replay(sid):
    path = os.path.join(out, f'{sid}.json')
    env = dict(os.environ)
    if jobs > 1 and 'PITCREW_LOG_DIR' in env:
        env['PITCREW_LOG_DIR'] = os.path.join(env['PITCREW_LOG_DIR'], f'replay{sid}')
        os.makedirs(env['PITCREW_LOG_DIR'], exist_ok=True)
    try:
        subprocess.run([ev.SIM, str(sid), '--db', db, '--saved-map', '--engine', '--warnings', '--summary', path] + extra,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False, timeout=600, env=env)
    except subprocess.TimeoutExpired:
        pass
    return sid, path


with ThreadPoolExecutor(max_workers=jobs) as pool:
    done = list(pool.map(replay, ids))
for sid, path in done:
    if not os.path.exists(path):
        print(f'{sid}: no summary')
        continue
    s = ev.add_seconds(json.load(open(path, encoding='utf-8')))
    probs = []
    for chk in ev.CHECKS:
        for p in chk(s):
            probs.append(p)
            problems_by_rule[chk.__name__] += 1
    s['problems'] = probs
    json.dump(s, open(path, 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
    totals['sessions'] += 1
    totals['lines'] += s['lines']
    totals['laps'] += s['laps']
    for who, n in s['per_persona'].items():
        totals['lines_' + who] += n
    if probs:
        all_problems.append((sid, s['track'], s['type'], probs))
print(dict(totals))
print('problems by rule:', dict(problems_by_rule))
for sid, track, typ, probs in all_problems:
    print(f'{sid} {track} {typ}:')
    for p in probs[:4]:
        print('   -', p)
