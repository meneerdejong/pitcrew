"""Execute the real BeamNG GE/vehicle replay bridge in LuaJIT; no game, UDP or installed mod changes."""
from pathlib import Path
import re
from lupa import luajit21

folder = Path(__file__).resolve().parents[2] / 'PitCrew.Services/Integrations/BeamNG'
ge = luajit21.LuaRuntime(unpack_returned_tuples=True)
ge.execute('''
sent={}; errors={}
function log(level,source,message) if level=='E' then errors[#errors+1]=message end end
be={getObjectCount=function() return 0 end,getPlayerVehicleID=function() return 42 end,
 sendToMailbox=function(self,name,value) sent[name]=value end}
core_replay={state={state='playback',loadedFile='replays/private-folder/race.rpl',
 framePositionSeconds=12.5,positionSeconds=12.7,speed=2,paused=false}}
''')
game = ge.execute((folder / 'pitcrew_game.lua').read_text())

def state():
    game.onUpdate(.2)
    parts = ge.globals().sent['pitcrewGame'].split('|')
    assert parts[0] == '4' and len(parts) == 29
    assert 'private-folder' not in '|'.join(parts)
    return parts

first = state()
assert first[24:] == ['59', '12.5000', '2.0000', '1', '42']
assert state()[27] == '1'  # no new segment on every clock update
ge.execute("core_replay.state.paused=true")
paused = state()
assert int(paused[24]) == 63 and paused[25] == '12.5000'
ge.execute("core_replay.state.framePositionSeconds=3; core_replay.state.positionSeconds=3.2")
rewound = state()
assert rewound[25] == '3.0000' and rewound[27] == '1'  # clock carries rewind; clip serial stays stable
ge.execute("core_replay.state.loadedFile='replays/another.rpl'")
assert state()[27] == '2'
ge.execute("core_replay.state.state='recording'")
recording = state()
assert recording[24:] == ['33', '-1.0000', '-1.0000', '2', '42']
ge.execute("core_replay.state.state='playback'; core_replay.state.framePositionSeconds=0/0; core_replay.state.positionSeconds=-1; core_replay.state.speed=math.huge")
invalid = state()
assert invalid[24:] == ['39', '-1.0000', '-1.0000', '3', '42']
ge.execute("core_replay=nil")
unknown = state()
assert unknown[24:] == ['0', '-1.0000', '-1.0000', '3', '0']

vehicle = luajit21.LuaRuntime(unpack_returned_tuples=True)
vehicle.execute('''
errors={}; mail=''
function log(level,source,message) if level=='E' then errors[#errors+1]=message end end
function vec3(x,y,z) return {x=x,y=y,z=z,set=function(self,a,b,c) self.x,self.y,self.z=a,b,c end} end
electrics={values={rpm=1000}}; v={data={information={name='Mock'},activeParts={},activePartsData={}}}
vehiclePath='vehicles/mock/' objectId=42
beamstate={damage=0,getPartDamageData=function() return {} end}; wheels={wheelRotators={}}
obj={queueGameEngineLua=function() end,getLastMailbox=function(self,name) if name=='pitcrewGame' then return mail else return '' end end,
 getPositionXYZ=function() return 1,2,3 end,getVelocityXYZ=function() return 0,0,0 end,
 getDirectionVector=function() return vec3(0,1,0) end,getDirectionVectorUp=function() return vec3(0,0,1) end}
''')
bridge = vehicle.execute((folder / 'pitcrew.lua').read_text())
bridge.init()
packet = vehicle.table()
for name, size in re.findall(r'(\w+)\[(\d+)\]', bridge.getStructDefinition()):
    if name != 'magic':
        packet[name] = vehicle.table_from({i: 0 for i in range(int(size))})
vehicle.globals().mail = '|'.join(first)
bridge.fillStruct(packet, .1)
assert packet.magic == 'PCB8' and packet.replayFlags == 59 and packet.replayPositionSeconds == 12.5
assert packet.replaySpeed == 2 and packet.replaySerial == 1 and packet.replayFocusVehicleId == 42
# Physics time is frozen. A fresh GE message must still deliver native pause/seek state immediately.
vehicle.globals().mail = '|'.join(paused)
bridge.fillStruct(packet, 0)
assert packet.replayFlags == 63
vehicle.globals().mail = '|'.join(rewound)
bridge.fillStruct(packet, 0)
assert packet.replayPositionSeconds == 3
vehicle.globals().mail = '|'.join(recording)
bridge.fillStruct(packet, 0)
assert packet.replayFlags == 33 and packet.replayPositionSeconds == -1
vehicle.globals().mail = '|'.join(unknown)
bridge.fillStruct(packet, 0)
assert packet.replayFlags == 0 and packet.replayPositionSeconds == -1
assert not list(ge.globals().errors.values()) and not list(vehicle.globals().errors.values())
print('PASS: actual BeamNG GE/vehicle bridge: native playback, image clock, pause at dtSim=0, rewind, clip serial, recording/live distinction, unknown/nonfinite fields, filename privacy')
