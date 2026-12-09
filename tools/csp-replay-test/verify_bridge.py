"""Execute the shipped CSP app against a read-only fake API; no game or socket is used."""
from __future__ import annotations

import json
from pathlib import Path
from lupa import LuaRuntime

root = Path(__file__).resolve().parents[2]
source = root / 'PitCrew.Services' / 'Integrations' / 'AssettoCorsa' / 'pitcrew.lua'
lua = LuaRuntime(unpack_returned_tuples=True)
lua.execute(r'''
script = {}
captured = {}
function vec3(x, y, z) return {x=x or 0,y=y or 0,z=z or 0} end
sim = {isReplayActive=true,isLive=false,isPaused=false,isSessionStarted=true,
  carsCount=2,focusedCar=1,currentSessionIndex=2,raceSessionType=3,trackLengthM=5793}
cars = {
  [0]={index=0,isActive=true,isConnected=true,physicsAvailable=true,
    racePosition=1,sessionLapCount=4,splinePosition=0.6,speedKmh=180,
    position=vec3(10,2,30),aabbSize=vec3(1.8,1.4,4.2),isInPit=false,isInPitlane=false},
  [1]={index=1,isActive=true,isConnected=true,physicsAvailable=true,
    racePosition=2,sessionLapCount=4,splinePosition=0.5,speedKmh=170,
    position=vec3(20,2,40),aabbSize=vec3(1.8,1.4,4.2),isInPit=false,isInPitlane=false}
}
ac = {
  SessionType={Practice=1,Qualify=2,Race=3,Hotlap=4,TimeAttack=5},
  getSim=function() return sim end, getCar=function(i) return cars[i] end,
  getTrackID=function() return 'monza' end, getTrackLayout=function() return '' end,
  getCarID=function() return 'bmw_m3_e30' end,
  getDriverName=function(i) return i == 0 and 'Ada "One"' or 'Bram Two' end,
  log=function() end
}
physics = {raycastTrack=function() error('replay must not run live physics raycasts') end}
web = {socket=function() return function(message) captured[#captured+1]=message end end}
''')
lua.execute(source.read_text(encoding='utf-8-sig'))
passed = 0

def check(value: bool, name: str) -> None:
    global passed
    if not value:
        raise AssertionError(name)
    passed += 1
    print('PASS ' + name)

def update(dt: float = 1/30) -> dict:
    lua.globals().script.update(dt)
    values = lua.globals().captured
    return json.loads(values[len(values)])

message = update()
check(message['rf']['replay'] is True and len(message['rf']['cars']) == 2,
      'standalone replay sends a named CSP field while isLive is false')
check(message['rf']['cars'][0]['name'] == 'Ada "One"' and message['rf']['focus'] == 1,
      'native driver names are escaped and the focused index stays explicit')
check(message['rf']['session'] == 'race' and message['rf']['cars'][0]['laps'] == 4,
      'CSP enum race=3 and native sessionLapCount are used without AC graphics enum guesses')
check(message['tl'] is None and 'physics' not in message['rf'] and 'class' not in message['rf']['cars'][0],
      'replay never creates live tracklimits, physics or invented classes')

lua.globals().sim.isPaused = True
before = len(lua.globals().captured)
for _ in range(4):
    update(0)
paused = json.loads(lua.globals().captured[len(lua.globals().captured)])
check(len(lua.globals().captured) > before and paused['rf']['paused'] is True,
      'zero-dt paused replay still emits an explicit transport heartbeat')
check('time' not in paused['rf'] and 'positionSeconds' not in paused['rf'],
      'heartbeat scheduling never fabricates replay-clock advancement')

lua.globals().sim.isPaused = False
lua.globals().sim.raceSessionType = 2
check(update()['rf']['session'] == 'qualify', 'CSP qualification enum stays qualification')
lua.globals().sim.raceSessionType = None
check(update()['rf']['session'] == 'unknown', 'missing CSP session type does not accidentally compare nil as Race')
lua.globals().sim.carsCount = 129
check(update()['rf'] is None, 'oversized CSP grids disable only the replay extension')
lua.globals().sim.carsCount = 2
lua.globals().cars[1].racePosition = None
check('rank' not in update()['rf']['cars'][1], 'missing native rank remains absent rather than becoming P1')

lua.globals().sim.isReplayActive = False
lua.globals().sim.isLive = False
before = len(lua.globals().captured)
lua.globals().script.update(1/30)
check(len(lua.globals().captured) == before, 'menus do not keep sending an old replay field')
lua.globals().sim.isLive = True
lua.globals().sim.focusedCar = 0
lua.globals().cars[0].speedKmh = 0
live = update()
check(live['rf'] is None and live['tl']['replay'] is False,
      'live driving preserves PCA1/TL1 and does not retain replay metadata')
print(f'{passed} shipped CSP bridge checks passed.')
