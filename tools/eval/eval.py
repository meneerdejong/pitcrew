"""Coaching evaluation: replay a fixed set of recorded sessions through the real CoachingEngine and score what the coaches say.

    python tools/eval/eval.py run  [--out tools/eval/results/<name>] [--sessions <list>]   replay every session in sessions.txt
    python tools/eval/eval.py diff <results A> <results B>            compare two runs (before and after a change)

The archive's night on Station (Server/tools/archive/night.py, step 4) runs this with its own list: last week's sessions of
every player, exported from Parquet to a small SQLite database (--db per line), with the archive's reference laps.

Part A of Docs/VISION-AI-HARNESS.md: every coaching change is tested against real sessions with numbers. Per session the
replay (tools/corner-coach-sim --engine --warnings --summary) gives the lines per coach, repeats of the same line within five
minutes and the longest silence; Carlo's lines over the same session (tools/carlo-sim --summary) are merged in on the same
clock. Fred and Ed get a simulated race of their own (tools/commentary-sim --summary, _commentary.json), since a recording
holds no field. The checks below are the owner's complaints turned into rules; a run lists every break.

The sessions live in the owner's local database (sessions.txt names them); results stay local (they hold coach lines, no
telemetry).
"""
import json
import os
import re
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
APP = os.path.dirname(os.path.dirname(HERE))
SIM = os.path.join(APP, 'tools', 'corner-coach-sim', 'CornerCoachSim', 'bin', 'Debug', 'net10.0-windows', 'CornerCoachSim.exe')
CARLO = os.path.join(APP, 'tools', 'carlo-sim', 'CarloSim', 'bin', 'Debug', 'net10.0-windows', 'CarloSim.exe')
COMMENTARY = os.path.join(APP, 'tools', 'commentary-sim', 'CommentarySim', 'bin', 'Debug', 'net10.0-windows', 'CommentarySim.exe')
COMMENTARY_RACE = ['--session', 'race', '--laps', '10', '--cars', '16', '--seed', '1']   # the same race every run

# The owner's complaints as rules: (name, function(summary) -> list of problems)
def _lines(s, who=None):
    return [l for l in s['lines_said'] if who is None or l['who'] == who]


def _instruction_patterns():
    """Jack's countdown instruction for the focus corner ("Stavelot. Flat out.") is said every lap on purpose."""
    data = json.load(open(os.path.join(APP, 'PitCrew.Services', 'Resources', 'coaching_responses.json'), encoding='utf-8'))
    pats = []
    for lang in data:
        jack = data[lang].get('Jack', {}) if isinstance(data[lang], dict) else {}
        for key, lines in jack.items():
            if key.startswith(('cc_instr_', 'cc_cue_')):
                for line in lines:
                    pats.append(re.compile('^' + re.sub(r'\\{\d\\}', '.+', re.escape(line)) + '$'))
    return pats


INSTRUCTIONS = _instruction_patterns()


def check_no_repeat_within_5_min(s):
    seen, out = [], []
    for l in s['lines_said']:
        if any(p.match(l['text']) for p in INSTRUCTIONS):
            continue
        t = _sec(l)
        if any(x == l['text'] and 0 <= t - y < 300 for x, y in seen):
            out.append(f"{l['t']} {l['who']}: repeated '{l['text'][:60]}'")
        seen.append((l['text'], t))
    return out


def check_shift_advice_rare(s):
    """'I almost get annoyed about getting the same advice over and over' (8 October): gear advice at most once per 5 laps."""
    gear = [l for l in _lines(s, 'Jack') if re.search(r'\bgear\b|versnelling|schakel', l['text'], re.I)]
    return [f"{len(gear)} gear lines in {s['laps']} laps"] if s['laps'] and len(gear) > max(1, s['laps'] // 5) else []


def check_no_kart_engineering(s):
    """A kart has no fuel, pit stops or tyre temperatures to talk about (8 October)."""
    if 'kart' not in (s.get('car') or '').lower():
        return []
    bad = [l for l in _lines(s, 'Carlo') if re.search(r'fuel|tyre|tire|pit|brandstof|band', l['text'], re.I)]
    return [f"{l['t']} Carlo in a kart: '{l['text'][:60]}'" for l in bad]


def check_off_lines_not_stacked(s):
    """One off-track moment, at most two Jack lines within 15 s (Donington replay, 8 October: there were three)."""
    out, jack = [], _lines(s, 'Jack')
    offish = [l for l in jack if re.search(r'\boff\b|again|caught you|grass|spun|spin', l['text'], re.I)]
    for i in range(len(offish) - 2):
        if _sec(offish[i + 2]) - _sec(offish[i]) <= 15:
            out.append(f"{offish[i]['t']}: three off lines within 15 s")
    return out


def _patterns(coach, keys):
    """The English lines of these triggers as patterns (a line may go on after the template: a diagnosis is added)."""
    data = json.load(open(os.path.join(APP, 'PitCrew.Services', 'Resources', 'coaching_responses.json'), encoding='utf-8'))
    lines = data['en'].get(coach, {})
    return [re.compile('^' + re.sub(r'\\{\d\\}', '.+', re.escape(line))) for key in keys for line in lines.get(key, [])]


CALM = _patterns('Jack', ['jack_ninety_percent', 'lap_consistency_poor', 'lap_consistency_very_poor'])
PUSH = _patterns('Jack', ['rc_clean_air'])
FRED_OFF = _patterns('Fred', ['off_track'])


def _sec(l):
    """Seconds of the line's clock time, on from the session's first day (add_seconds) when known."""
    if 's' in l:
        return l['s']
    h, m, x = map(int, l['t'].split(':'))
    return h * 3600 + m * 60 + x


def _with_seconds(lines, start=None):
    """Each line's time in seconds that go on past midnight ('t' is only HH:MM:SS): a race that crossed midnight had three
    off lines "within 15 s" (another player's Curvelo race, 23 October), one at 23:59 and two after 00:00. 'start' is the
    session's first sample (the sims write it), so two lists of the same session land on the same clock."""
    day, prev = 0, None
    if start:
        h, m, x = map(int, start.split(':'))
        prev = h * 3600 + m * 60 + x
    for l in lines:
        h, m, x = map(int, l['t'].split(':'))
        t = h * 3600 + m * 60 + x
        if prev is not None and t + day < prev - 12 * 3600:
            day += 86400
        l['s'] = prev = t + day
    return lines


def add_seconds(s):
    _with_seconds(s['lines_said'], s.get('start'))
    return s


SAME_LINE_S = 5     # the same words from the same coach this close together in two replays are one line in the app


def merge_lines(s, other):
    """Another simulator's lines over the same session (Carlo) into the summary: one list on one clock, the counts together.
    Repeats are each sim's own (a coach repeats himself, not the other); the longest silence is over all of them.

    The engine replay runs a Carlo of its own (the CoachingEngine has its race engineer), so a line both replays say at the
    same moment is one line in the app, counted once: on 12 November 2026 Carlo's "no fuel numbers yet" before a race
    start came out of both a second apart and was reported as a line repeated within five minutes."""
    start = s.get('start') or other.get('start')
    mine = _with_seconds(s['lines_said'], start)
    theirs = [l for l in _with_seconds(other.get('lines_said', []), start)
              if not any(m['who'] == l['who'] and m['text'] == l['text'] and abs(m['s'] - l['s']) <= SAME_LINE_S for m in mine)]
    merged = sorted(mine + theirs, key=lambda l: l['s'])
    s['lines_said'] = merged
    s['lines'] = len(merged)
    for l in theirs:
        s['per_persona'][l['who']] = s['per_persona'].get(l['who'], 0) + 1
    s['repeats_5min'] = s.get('repeats_5min', 0) + other.get('repeats_5min', 0)
    if len(merged) > 1:
        s['longest_silence_s'] = max(b['s'] - a['s'] for a, b in zip(merged, merged[1:]))
    return s


def replay_carlo(sid, extra, out):
    """Carlo (tools/carlo-sim) over the same session: his lines in the summary's shape, or None when the sim is not built or
    the replay failed. Of the replay arguments only --db and --lang mean anything to him. The file starts with '_' so the
    archive's night does not count it as a session."""
    if not os.path.exists(CARLO):
        return None
    path = os.path.join(out, f'_carlo_{sid}.json')
    args = []
    for flag in ('--db', '--lang'):
        if flag in extra and extra.index(flag) + 1 < len(extra):
            args += [flag, extra[extra.index(flag) + 1]]
    if os.path.exists(path):
        os.remove(path)
    subprocess.run([CARLO, sid, '--summary', path] + args, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False)
    if not os.path.exists(path):
        return None
    return json.load(open(path, encoding='utf-8'))


def commentary(out):
    """Fred and Ed over the same simulated race every run (tools/commentary-sim): the recordings hold no field, so the duo is
    scored here. Written as _commentary.json, which is not a session; only the repeat rule applies."""
    if not os.path.exists(COMMENTARY):
        return None
    path = os.path.join(out, '_commentary.json')
    if os.path.exists(path):
        os.remove(path)
    subprocess.run([COMMENTARY] + COMMENTARY_RACE + ['--summary', path], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                   check=False)
    if not os.path.exists(path):
        print('commentary: no summary (the simulated race failed)')
        return None
    c = add_seconds(json.load(open(path, encoding='utf-8')))
    c['problems'] = check_no_repeat_within_5_min(c)
    json.dump(c, open(path, 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
    print(f"commentary race ({' '.join(COMMENTARY_RACE)}): lines {c['lines']} {dict(sorted(c['per_persona'].items()))}  "
          f"repeats {c['repeats_5min']}  silence {c['longest_silence_s']:.0f}s  talking {c.get('talking_pct', 0)}%  "
          f"problems {len(c['problems'])}")
    return c


def check_calm_and_push_apart(s):
    """'Give me three calm laps' and 'a good moment to work on something, carry more speed' in one breath (Kansai replays,
    17 October): a calm-down line and a push tip are never within 20 s of each other."""
    jack = _lines(s, 'Jack')
    calm = [l for l in jack if any(p.match(l['text']) for p in CALM)]
    push = [l for l in jack if any(p.match(l['text']) for p in PUSH)]
    return [f"{c['t']}: calm-down and push tip {abs(_sec(c) - _sec(p))} s apart" for c in calm for p in push
            if abs(_sec(c) - _sec(p)) <= 20]


NINETY = _patterns('Jack', ['jack_ninety_percent'])
NINETY_DONE = _patterns('Jack', ['jack_ninety_done'])
PUSH_MARKS = _patterns('Jack', ['cc_fb_brake_early', 'cc_fb_brake_early_quiet', 'cc_fb_pressure_soft', 'cc_fb_throttle_late'])


def check_calm_laps_not_pushed(s):
    """"Three calm laps at ninety percent: brake a bit earlier" and then "25 metres early on the brakes, wait for my call"
    (Kansai replay, 21 October): while the calm laps last (until "that's the rhythm back", at most 3 minutes here), no push
    towards the best run's marks."""
    jack, out = _lines(s, 'Jack'), []
    for i, l in enumerate(jack):
        if not any(p.match(l['text']) for p in NINETY):
            continue
        for later in jack[i + 1:]:
            if _sec(later) - _sec(l) > 180 or any(p.match(later['text']) for p in NINETY_DONE):
                break
            if any(p.match(later['text']) for p in PUSH_MARKS) or 'early on the brakes' in later['text']:
                out.append(f"{later['t']}: '{later['text'][:50]}' during the calm laps asked at {l['t']}")
    return out


def check_no_off_at_the_start(s):
    """AMS2 has the lap invalid from the first frame of a race, and Fred said 'drops a wheel off' twelve seconds into every
    race of the replays (17 October): no off named in the first 30 s."""
    if not s['lines_said']:
        return []
    start = _sec(s['lines_said'][0])
    return [f"{l['t']} Fred: off at the start '{l['text'][:50]}'" for l in _lines(s, 'Fred')
            if any(p.match(l['text']) for p in FRED_OFF) and _sec(l) - start <= 30]


OFF_LINE = re.compile(r"(?:off|wide|grass|gravel|spun|spin)", re.I)
OFF_AT = re.compile(r"(?:off at|at|in the grass at|wide at) ([A-Z][\w' -]+?)[.!,]|^([A-Z][\w' -]+?), you're off")
CAUGHT = re.compile(r"^(.+?) has caught you out|moment at ([A-Z][\w' -]+?)[.!,]")


def check_incident_corner_matches_off(s):
    """One off, one corner: "Turn 10 again" from the off call and "Turn 11 has caught you out twice now" from the corner coach,
    25 s apart, for the same moments (Laguna Seca race, 21 October). A "caught you out" line names a corner that an off line of
    the last 40 s named too, or no off line was said. Only off lines count ("at" in any other line is not a place), and a
    corner the session already had an off line for may be a real repeat there (Daytona: a small off at turn 4, then the real
    one at West Horseshoe)."""
    out, jack = [], _lines(s, 'Jack')
    for i, l in enumerate(jack):
        m = CAUGHT.search(l['text'])
        if not m:
            continue
        corner = (m.group(1) or m.group(2)).strip()
        named, ever = [], set()
        for prev in jack[:i]:
            if CAUGHT.search(prev['text']) or not OFF_LINE.search(prev['text']):
                continue
            places = [x.strip() for g in OFF_AT.findall(prev['text']) for x in g if x]
            ever.update(places)
            if 0 <= _sec(l) - _sec(prev) <= 40:
                named += places
        if named and corner not in named and corner not in ever:
            out.append(f"{l['t']}: '{corner}' caught you out, but the off just before was at {', '.join(sorted(set(named)))}")
    return out


MEMORY_START = _patterns('Jack', ['mem_first_visit', 'mem_known_other_game', 'mem_new_car', 'mem_trouble_turn', 'mem_focus_again', 'mem_progress',
                                    'mem_last_best'])
MEMORY_BEST = _patterns('Jack', ['mem_beat_best'])


def check_memory_once(s):
    """The coaches' memory (21 October): one line about earlier sessions at the start, 'best ever here' at most once."""
    jack = _lines(s, 'Jack')
    start = [l for l in jack if any(p.match(l['text']) for p in MEMORY_START)]
    best = [l for l in jack if any(p.match(l['text']) for p in MEMORY_BEST)]
    out = [f"{len(start)} memory lines at the start" for _ in [0] if len(start) > 1]
    out += [f"{len(best)} 'best ever here' lines" for _ in [0] if len(best) > 1]
    return out


CHECKS = [check_no_repeat_within_5_min, check_shift_advice_rare, check_no_kart_engineering, check_off_lines_not_stacked,
          check_calm_and_push_apart, check_no_off_at_the_start, check_incident_corner_matches_off, check_memory_once,
          check_calm_laps_not_pushed]


def sessions(path=None):
    """The session list: one id per line with extra replay arguments (--db, --reference, ...); # starts a comment."""
    with open(path or os.path.join(HERE, 'sessions.txt'), encoding='utf-8') as f:
        for line in f:
            line = line.split('#')[0].strip()
            if line:
                yield line.split()


def why_failed(proc):
    """The reason a simulator gave for stopping: its unhandled exception, or its last line. Short, for one line of a report."""
    lines = [l.strip() for l in ((proc.stderr or '') + '\n' + (proc.stdout or '')).splitlines() if l.strip()]
    for l in lines:
        if 'Unhandled exception' in l or 'Exception:' in l:
            return re.sub(r'^Unhandled exception\.\s*', '', l)[:220]
    return (lines[-1][:220] if lines else f'exit {proc.returncode}, nothing said')


def run(out, session_list=None):
    """Returns how many replays failed. A failed replay used to be one quiet line: from 11 to 12 November 2026 every replay
    of the archive's night failed (the simulator read a column the night's export did not have) and nobody saw it."""
    os.makedirs(out, exist_ok=True)
    total = {'sessions': 0, 'lines': 0, 'repeats': 0, 'problems': 0, 'failed': 0}
    for parts in sessions(session_list):
        sid, extra = parts[0], parts[1:]
        path = os.path.join(out, f'{sid}.json')
        if os.path.exists(path):
            os.remove(path)                 # a summary of an earlier run is not this run's
        # --no-engineer when carlo-sim is there to play Carlo's strategy: the engine's own engineer has no fuel or tyres here
        engineer = ['--no-engineer'] if os.path.exists(CARLO) else []
        proc = subprocess.run([SIM, sid, '--saved-map', '--engine', '--warnings', '--summary', path] + engineer + extra,
                              capture_output=True, text=True, encoding='utf-8', errors='replace', check=False)
        if not os.path.exists(path):
            total['failed'] += 1
            print(f'{sid}: no summary ({why_failed(proc)})')
            continue
        s = json.load(open(path, encoding='utf-8'))
        carlo = replay_carlo(sid, extra, out)
        if carlo:
            s = merge_lines(s, carlo)
        s = add_seconds(s)
        # The simulators count every line said twice within five minutes, Jack's count-down for the focus corner too
        # ("Turn 5. 100 percent on the brake." once a lap, on purpose). The night reported those as repeats (19 on 28 Nov
        # 2026, all of them count-downs). Here they are counted apart, and repeats are what the rule below calls one.
        s['countdown_calls'] = sum(1 for l in s['lines_said'] if any(p.match(l['text']) for p in INSTRUCTIONS))
        s['repeats_5min'] = len(check_no_repeat_within_5_min(s))
        problems = [p for c in CHECKS for p in c(s)]
        s['problems'] = problems
        json.dump(s, open(path, 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
        total['sessions'] += 1
        total['lines'] += s['lines']
        total['repeats'] += s['repeats_5min']
        total['problems'] += len(problems)
        print(f"{sid:>4} {s['track'][:18]:18} {s['type']:10} laps {s['laps']:3}  lines {s['lines']:3} "
              f"{dict(sorted(s['per_persona'].items()))}  repeats {s['repeats_5min']}  silence {s['longest_silence_s']:.0f}s  "
              f"problems {len(problems)}")
        for p in problems[:5]:
            print('      -', p)
    duo = commentary(out)
    if duo:
        total['commentary'] = {'lines': duo['lines'], 'repeats': duo['repeats_5min'], 'problems': len(duo['problems'])}
    json.dump(total, open(os.path.join(out, '_total.json'), 'w'), indent=1)
    print('total', total)
    return total['failed']


def diff(a, b):
    for name in sorted(os.listdir(b)):
        if not name.endswith('.json') or name.startswith('_'):
            continue
        pa, pb = os.path.join(a, name), os.path.join(b, name)
        if not os.path.exists(pa):
            continue
        sa, sb = json.load(open(pa, encoding='utf-8')), json.load(open(pb, encoding='utf-8'))
        print(f"{name[:-5]:>4} lines {sa['lines']}->{sb['lines']}  repeats {sa['repeats_5min']}->{sb['repeats_5min']}  "
              f"problems {len(sa.get('problems', []))}->{len(sb.get('problems', []))}")


if __name__ == '__main__':
    if len(sys.argv) >= 2 and sys.argv[1] == 'run':
        out = sys.argv[sys.argv.index('--out') + 1] if '--out' in sys.argv else os.path.join(HERE, 'results', 'latest')
        # --sessions <file>: another list than sessions.txt (the archive's night on Station writes one per run)
        session_list = sys.argv[sys.argv.index('--sessions') + 1] if '--sessions' in sys.argv else None
        # Exit 1 when a replay failed: the caller (the night) must not take silence for "nothing to say"
        sys.exit(1 if run(out, session_list) else 0)
    elif len(sys.argv) == 4 and sys.argv[1] == 'diff':
        diff(sys.argv[2], sys.argv[3])
    else:
        print(__doc__)
