"""tools/carlo-sim/fuel_eval.py: only earlier laps know, only later laps are the answer. python -m pytest tools/carlo-sim"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import fuel_eval as fe  # noqa: E402


def lap_frames(lap, start_s, fuel_start, burn, capacity=100.0, length=1000.0, pit=0, steps=100):
    out = []
    for i in range(steps):
        share = i / steps
        out.append((start_s + share * 60, lap, share * length, (fuel_start - burn * share) / capacity, pit))
    return out


def stint(burns, fuel=90.0, first_lap=0, t=0.0, pit_lap=None):
    frames = []
    for n, burn in enumerate(burns):
        frames += lap_frames(first_lap + n, t, fuel, burn, pit=1 if n == pit_lap else 0)
        fuel -= burn
        t += 60
    return frames


def test_driven_laps_measure_what_the_tank_lost_and_skip_the_pit():
    laps = fe.driven_laps(stint([3.0, 3.1, 2.9, 3.0], pit_lap=1), 100.0, 1000.0, race=True)
    assert laps[0].used is not None and abs(laps[0].used - 3.0 * 0.99) < 0.02      # the frames stop one step before the line
    assert laps[1].used is None


def test_a_lap_column_stuck_on_one_number_still_gives_driven_laps():
    frames = []
    fuel, t = 90.0, 0.0
    for _ in range(4):
        frames += lap_frames(0, t, fuel, 3.0)
        fuel -= 3.0
        t += 60
    assert len([x for x in fe.driven_laps(frames, 100.0, 1000.0, True) if x.used is not None]) >= 3


def test_nothing_about_the_answer_leaks_into_the_estimate():
    base = [fe.Lap(u, 0, c) for u, c in ((3.0, 0.0), (3.2, 3.0), (3.1, 3.1), (3.0, 3.05), (3.1, 3.1), (3.0, 3.1), (3.2, 3.1), (3.0, 3.1))]
    a = fe.decisions(base, horizon=3)
    changed = [fe.Lap(x.used, x.stint, x.carlo) for x in base]
    changed[-1].used = 9.9                 # a later lap: the answer changes, the estimates made before it do not
    b = fe.decisions(changed, horizon=3)
    for x, y in zip(a, b):
        for m in fe.METHODS:
            assert x.get(m) == y.get(m)
    assert a[-1]['actual'] != b[-1]['actual']


def test_a_stop_ends_the_horizon_and_the_first_lap_of_a_stint_is_not_known():
    laps = [fe.Lap(9.0, 0), fe.Lap(3.0, 0), fe.Lap(3.0, 0), fe.Lap(3.0, 1), fe.Lap(3.0, 1)]
    rows = fe.decisions(laps, horizon=2)
    assert rows and all(r['known'] >= 0 for r in rows)
    assert rows[0]['actual'] == 3.0 and 'median_all' not in rows[0]        # lap 0 is the opening lap


def test_carlo_port_takes_the_last_five_and_skips_pit_laps():
    c = fe.CarloFuel(race=True)
    fuel = 80.0
    for lap in range(8):
        for f in (fuel, fuel - 1.0, fuel - 2.0):
            c.update(f, lap, lap == 3)
        fuel -= 2.0
        c.update(fuel, lap + 1, False)
    assert c.has_estimate and 1.5 <= c.estimate() <= 2.5


def test_unknown_is_not_zero():
    assert 'carlo' not in fe.decisions([fe.Lap(3.0, 0), fe.Lap(3.0, 0)], horizon=1)[0]


def test_one_far_too_high_lap_does_not_count_two_do():
    # The same numbers as CarloSim --fuel-check, on the C# FuelModel
    def mean(laps):
        c = fe.CarloFuel(race=True, guard=True)
        c.per_lap = list(laps)
        return c.recent_mean()
    assert abs(mean([17.72, 2.12, 1.84]) - 1.98) < 0.01
    assert abs(mean([2.05, 2.05, 2.02, 2.07, 18.35]) - 2.0475) < 0.01
    assert abs(mean([2, 2, 2, 4, 4]) - 2.8) < 0.01
    assert abs(mean([17.72, 2.12]) - 9.92) < 0.01
    assert abs(mean([2, 2.2, 2.1, 1.9, 2.3]) - 2.1) < 0.01
