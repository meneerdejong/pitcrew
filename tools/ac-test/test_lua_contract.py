"""Execute the actual bridge with inert CSP/WebSocket stubs; requires lupa.

No game, socket, file output or physics API is started by this test.
"""
import json
from pathlib import Path
from lupa import LuaRuntime

lua = LuaRuntime(unpack_returned_tuples=True)
lua.execute(r'''
script = {}
messages = {}
vec3 = function() return {x=0,y=0,z=0} end
user = {
  physicsAvailable=true, isActive=true, timestamp=12000,
  aabbSize={x=1.76,y=1.37,z=4.35}, splinePosition=.25,
  wheelsOutside=1, isLapValid=false, isLastLapValid=false,
  lapCutsCount=2, lastLapCutsCount=3, currentPenaltyType=0, currentPenaltyParameter=0,
  wheels={
    [0]={contactPoint={x=1,y=2,z=3}, position={x=1,y=2.3,z=3},
      surfaceValidTrack=false, surfaceSectionIndex=1,surfaceOriginIndex=0,
      surfacePitlane=false,tyreWidth=.225,tyreRadius=.30445},
    [1]={surfaceValidTrack=true}, [2]={}, [3]={}
  }
}
focused = {speedKmh=0,aabbSize={x=8,y=3,z=9}}
sim = {isLive=true,isPaused=false,isReplayActive=false,focusedCar=1,
  time=12000,frame=42,allowedTyresOut=2,penaltiesEnabled=false}
ac = {
  getSim=function() return sim end,
  getCar=function(index) if index==0 then return user else return focused end end,
  getTrackID=function() return 'mod"track\\path' end,
  getTrackLayout=function() return '' end,
  getCarID=function(index) assert(index==0); return 'bmw_m3_e30' end,
  getTrackAISplineSides=function(progress) assert(progress==.25); return {x=2.5,y=8.5} end,
  log=function() end
}
web = {socket=function(url, unused, callback, options)
  assert(url=='ws://127.0.0.1:4581/pitcrew')
  callback('{"m":"PITCREW"}')
  return function(message) messages[#messages+1]=message end
end}
''')
source = Path(__file__).resolve().parents[2] / 'PitCrew.Services/Integrations/AssettoCorsa/pitcrew.lua'
lua.execute(source.read_text(encoding='utf-8-sig'))


def send():
    before = len(lua.globals().messages)
    lua.execute('script.update(1/30)')
    after = len(lua.globals().messages)
    return json.loads(lua.globals().messages[after]) if after > before else None


packet = send()
assert packet['m'] == 'PCA1' and packet['vw'] == 8  # legacy proximity follows focus
assert packet['tl']['car'] == 'bmw_m3_e30'  # limits follow user car 0
assert packet['tl']['bodySize'] == [1.76, 1.37, 4.35]
assert packet['tl']['track'] == 'mod"track\\path'
assert packet['tl']['time'] == 12 and packet['tl']['aiLeft'] == 2.5
assert packet['tl']['lapValid'] is False and packet['tl']['penaltiesEnabled'] is False
assert packet['tl']['wheels'][0]['valid'] is False
assert 'valid' not in packet['tl']['wheels'][2]
lua.execute('user.wheels[0].contactPoint.x=math.huge; user.aabbSize=nil')
packet = send()
assert 'contact' not in packet['tl']['wheels'][0]
assert 'bodySize' not in packet['tl']  # no inherited average-size fallback
lua.execute('user.physicsAvailable=false')
assert send()['tl'] is None
lua.execute('user.physicsAvailable=true; sim.isReplayActive=true')
assert send()['tl'] is None
lua.execute('sim.isReplayActive=false; sim.isPaused=true')
assert send() is None  # receiver's freshness watchdog expires the previous state
print('PASS: actual Lua contract, user/focus separation, escaping, false/unknown, nonfinite, physics/replay/pause.')
