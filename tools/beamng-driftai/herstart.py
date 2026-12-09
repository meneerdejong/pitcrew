"""Alles weer opzetten na een herstart van het spel.

Een herstart gooit het gespawnde voertuig, de ingeladen regelaar en het voertuig-id
weg. De route en de opgenomen rijstijl staan op schijf en blijven dus wel staan.

Draaien vanuit App/:  python tools/beamng-driftai/herstart.py [model] [config]
"""
import json
import math
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import tune

MODEL = sys.argv[1] if len(sys.argv) > 1 else 'bx'
CONFIG = sys.argv[2] if len(sys.argv) > 2 else 'pro_drift_M'
ROUTE = os.path.join(os.environ.get('TEMP', '.'), 'pitcrew-driftroute.json')
BEWAARD = os.path.join(os.environ.get('TEMP', '.'), 'pitcrew-bewaard', 'pitcrew-driftroute.json')

print(tune.call('get_status')[:140])
speler = int(tune.call('get_player_vehicle_id').strip())
print('speler is', speler)

print(tune.call('spawn', model=MODEL, config=CONFIG, add=True))
time.sleep(3.5)
ids = [v['id'] for v in json.loads(tune.call('get_vehicles'))]
ai = [i for i in ids if i != speler]
if not ai:
    raise SystemExit('geen nieuw voertuig gevonden')
ai = max(ai)
print('AI-auto is', ai)

# speler weer in zijn eigen auto
tune.call('run_lua', code=f'be:enterVehicle(0, scenetree.findObjectById({speler}))')
time.sleep(1.2)

tune.TARGET[0] = ai
with open(tune.TARGET_FILE, 'w', encoding='utf-8') as h:
    h.write(str(ai))
print('doel gezet op', ai)

print(tune.cmd_push() or 'geduwd')

# route terugzetten als hij weg is
if not os.path.exists(ROUTE) and os.path.exists(BEWAARD):
    import shutil
    shutil.copy2(BEWAARD, ROUTE)
    print('route teruggezet uit de bewaarmap')

if os.path.exists(ROUTE):
    pts = json.loads(open(ROUTE, encoding='utf-8').read())
    print(f'route: {len(pts)} punten')
    a, b = pts[0], pts[1]
    ang = math.atan2(b[1] - a[1], b[0] - a[0])
    rr = json.loads(tune.call('raycast', **{'from': {'x': a[0], 'y': a[1], 'z': 240.0},
                                            'to': {'x': a[0], 'y': a[1], 'z': 80.0}}))
    z = (rr['pt']['z'] if rr.get('hit') else 125.0) + 0.6
    tune.call('set_position', id=ai, pos={'x': a[0], 'y': a[1], 'z': z})
    time.sleep(1.3)
    for _ in range(5):
        r = tune.vehicle_lua('local f=obj:getDirectionVector() '
                             'return string.format("%.4f %.4f", f.x, f.y)', wait=0.12)
        fx, fy = [float(v) for v in json.loads(r)[str(ai)].split()]
        d = math.atan2(math.sin(ang - math.atan2(fy, fx)), math.cos(ang - math.atan2(fy, fx)))
        if abs(d) < 0.03:
            break
        j = json.loads(tune.call('get_position', id=ai))['rot']
        s2, c2 = math.sin(-d / 2), math.cos(-d / 2)
        tune.call('set_position', id=ai, pos={'x': a[0], 'y': a[1], 'z': z},
                  rot={'x': c2 * j['x'] + s2 * j['y'], 'y': c2 * j['y'] - s2 * j['x'],
                       'z': c2 * j['z'] + s2 * j['w'], 'w': c2 * j['w'] - s2 * j['z']})
        time.sleep(0.9)
    print('op de start van de lijn gezet')

# de instellingen waarmee hij twee schone ronden reed
WERKT = ('speed=26,maxSpeedKmh=30,driveGear=2,shiftUpKmh=15,shiftMidKmh=99,'
         'maxDriftThrottle=0.5,baseThrottle=0.25,slipTargetDeg=8,slipTargetMax=14,'
         'maxLeftFoot=0.4,leftFootFrom=2,flickFromDeg=999,maxDamage=20000,'
         'routeReach=4,centreGain=0')
print('werkende instellingen (twee schone ronden, 100% op de baan, schade 25):')
print('  ' + WERKT)
