"""
Fred against the truth of a SIMULATED race (tools/commentary-sim --truth). Recorded sessions hold no field, so this says nothing about
a real race: it checks that what he says agrees with what the simulation knew at that moment, over many seeds and situations. Whether
he is good to listen to is for a person to judge; a line that passes here is only not wrong in these ways.

    python tools/commentary-sim/fred_eval.py --sim <CommentarySim.exe> --out <folder> [--seeds 8]
"""
from __future__ import annotations

import argparse
import collections
import json
import os
import re
import subprocess
import sys

SCENARIOS = {
    'standard': [],
    'sprint 5 laps': ['--laps', '5'],
    'long 30 laps': ['--laps', '30'],
    'small field': ['--cars', '6'],
    'full field': ['--cars', '24'],
    'multiclass': ['--multiclass', '--cars', '21'],
    'crashes': ['--crashes', '--laps', '15', '--cars', '20'],
    'spin in front of the player': ['--spin-ahead'],
    'player pits': ['--player-pit', '6'],
    'rain': ['--rain-at', '4'],
    'pit flag late': ['--late-pit-flag'],
    'no field data': ['--no-field'],
    'server feed': ['--server-feed'],
    'joins at lap 4 (replay)': ['--join-lap', '4'],
    'running commentary': ['--continuous'],
    'other coaches talking': ['--busy', '20'],
    'qualifying': ['--session', 'qualify'],
}

PIT_WORK = re.compile(r"\b(new|fresh) (tyres|tires|rubber)\b|\brefuel|\btyre change\b|\bchanged? (the )?tyres\b|\bfuel(led)? (up|stop)\b", re.I)
LEADS = r"\b{name}\b (?:now )?(?:leads|heads(?! for| to| into))\b"
OUT = re.compile(r"out of the race|retire", re.I)
WON = re.compile(r"\bwins\b|\bhas won\b|\bvictory\b", re.I)
GRID = re.compile(r"grid|start|started|from P\d+ (?:on|at)", re.I)
PLACE = re.compile(r"\bP(\d{1,2})\b")
# A pit entry, a retirement or a spin name the place the car had when it happened, before it dropped back: not checked here.
PLACE_TRIGGERS = {'battle', 'overtake'}
# Said out loud as his own forecast ("Time for my call"), and "one lap from victory": no claim that it has happened
FORECAST = re.compile(r"my call|one lap from|barring|looks set|as it stands", re.I)


def _mention(name: str, text: str) -> bool:
    return re.search(r"(?<![\w'-])" + re.escape(name) + r"(?![\w'-])", text, re.I) is not None


def check_race(truth: dict) -> list[tuple[str, dict]]:
    """Each (check, line) that disagrees with the simulation."""
    out: list[tuple[str, dict]] = []
    others = [c for c in truth['field'] if not c['player']]
    by_surname = {c['surname']: c['name'] for c in truth['field']}
    seen: dict[str, float] = {}
    first_finish = truth.get('first_finish', -1)
    for line in truth['lines']:
        if line['who'] not in ('Fred', 'Ed'):       # the simulated Jack or Carlo holding the air
            continue
        text, trig = line['text'], line['trigger']
        named = [s for s in by_surname if _mention(s, text)]
        if truth.get('no_field') and any(_mention(c['surname'], text) for c in others):
            out.append(('driver_without_field_data', line))
        if PIT_WORK.search(text):
            out.append(('stop_as_proven_tyres_or_fuel', line))
        if trig.startswith('overtake'):
            # The first name made the move; anyone else named in it has lost the place. In trouble: it was handed over.
            passed = [s for s in named[1:] if by_surname[s] in line['trouble']]
            if passed:
                out.append(('handed_place_called_overtake', line))
        for s in named:
            if re.search(LEADS.format(name=re.escape(s)), text, re.I) and truth['session'] == 'race' and trig != 'race_update_class' \
                    and by_surname[s] not in line['order'][:2] and line['order']:
                out.append(('wrong_leader', line))
        if trig == 'driver_retired' or (OUT.search(text) and trig.startswith('driver')):
            if named and 'hands the lead' not in text and not any(by_surname[s] in line['retired'] for s in named):
                out.append(('retired_but_running', line))
        if WON.search(text) and truth['session'] == 'race' and 0 <= line['t'] < first_finish:
            out.append(('forecast_of_the_result' if FORECAST.search(text) else 'result_before_the_flag', line))
        if first_finish < 0 and WON.search(text) and truth['session'] == 'race':
            out.append(('result_without_a_finish', line))
        if trig in PLACE_TRIGGERS and truth['session'] == 'race' and named and not truth.get('class_positions'):
            order = line['order']
            for sentence in re.split(r'(?<=[.!?])\s+', text):
                if GRID.search(sentence):
                    continue
                for m in PLACE.finditer(sentence):
                    p = int(m.group(1))
                    here = [order.index(by_surname[s]) + 1 for s in named if by_surname[s] in order]
                    if here and all(abs(h - p) > 2 for h in here):
                        out.append(('place_far_from_the_truth', line))
        if text in seen and line['t'] - seen[text] < 300:
            out.append(('same_line_within_5_min', line))
        seen[text] = line['t']
    return out


def attention(truth: dict) -> dict:
    counts = collections.Counter()
    for line in truth['lines']:
        for c in truth['field']:
            if _mention(c['surname'], line['text']):
                counts[c['name']] += 1
    total = sum(counts.values()) or 1
    # How much of what Fred says names the player (the owner, 11 November 2026: "He is a presenter. He should be focused on
    # the race not specifically on me"): the share of his lines with the player's name in it, and how the player ranks
    # among the drivers by mentions (1 = named more than anyone).
    me = next((c for c in truth['field'] if c['player']), None)
    spoken = [line for line in truth['lines'] if line['who'] in ('Fred', 'Ed')]
    mine = sum(1 for line in spoken if me and _mention(me['surname'], line['text']))
    rank = 1 + sum(1 for name, n in counts.items() if me and name != me['name'] and n > counts.get(me['name'], 0))
    return {'named': len(counts), 'field': len(truth['field']), 'top_share': round(max(counts.values(), default=0) / total * 100),
            'player_share': round(mine / max(len(spoken), 1) * 100), 'player_rank': rank}


def run(sim: str, out_dir: str, seeds: int, log=print) -> dict:
    os.makedirs(out_dir, exist_ok=True)
    report: dict = {'note': 'simulated races only', 'seeds': seeds, 'scenarios': {}}
    examples: list[str] = []
    for name, extra in SCENARIOS.items():
        totals = collections.Counter()
        lines = laps = 0
        named, field, top = 0, 0, 0
        player_share, player_rank = 0, 0
        triggers = collections.Counter()
        failed = 0
        for seed in range(1, seeds + 1):
            path = os.path.join(out_dir, 'truth.json')
            cmd = [sim, '--seed', str(seed), '--truth', path, *extra]
            proc = subprocess.run(cmd, capture_output=True, text=True, encoding='utf-8', errors='replace')
            if proc.returncode != 0 or not os.path.exists(path):
                failed += 1
                continue
            with open(path, encoding='utf-8') as fh:
                truth = json.load(fh)
            os.remove(path)
            truth['class_positions'] = '--multiclass' in extra
            for check, line in check_race(truth):
                totals[check] += 1
                if sum(1 for e in examples if e.startswith(check)) < 8:
                    examples.append(f"{check} | {name} seed {seed} | {line['t']:.0f}s {line['trigger']}: {line['text']}"
                                    f" | leader {line['order'][:1]} trouble {line['trouble']}")
            lines += len(truth['lines'])
            laps += truth['laps']
            for line in truth['lines']:
                triggers[line['trigger']] += 1
            a = attention(truth)
            named += a['named']; field += a['field']; top += a['top_share']
            player_share += a['player_share']; player_rank += a['player_rank']
        n = max(seeds - failed, 1)
        report['scenarios'][name] = {'runs': n, 'failed': failed, 'lines': lines, 'lines_per_race': round(lines / n, 1), 'problems': dict(totals),
                                     'drivers_named_share': round(named / max(field, 1) * 100), 'top_driver_share_mean': round(top / n),
                                     'player_line_share_mean': round(player_share / n), 'player_mention_rank_mean': round(player_rank / n, 1),
                                     'triggers_top': dict(triggers.most_common(5))}
        log(f'{name}: {lines} regels, speler in {round(player_share / n)}% van de regels (rang {round(player_rank / n, 1)}), {dict(totals)}')
    with open(os.path.join(out_dir, 'fred-eval.json'), 'w', encoding='utf-8') as fh:
        json.dump(report, fh, indent=1, ensure_ascii=False)
    with open(os.path.join(out_dir, 'fred-eval-voorbeelden.txt'), 'w', encoding='utf-8') as fh:
        fh.write('\n'.join(sorted(examples)))
    return report


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument('--sim', required=True)
    ap.add_argument('--out', required=True)
    ap.add_argument('--seeds', type=int, default=8)
    a = ap.parse_args()
    report = run(a.sim, a.out, a.seeds)
    total = collections.Counter()
    for s in report['scenarios'].values():
        total.update(s['problems'])
    print('totaal:', dict(total))
    return 0


if __name__ == '__main__':
    sys.exit(main())
