"""Offline Lua execution with mocked engine objects; requires the local lupa runtime.

Executes the shipped PitCrew bridge itself, not a reimplementation. No simulator,
network, file output or engine injection is involved.
"""
from pathlib import Path
import re
from lupa import LuaRuntime

folder = Path(__file__).resolve().parents[2] / 'PitCrew.Services/Integrations/BeamNG'
lua = LuaRuntime(unpack_returned_tuples=True)
lua.execute('''
errors = {}
function log(level, source, message) if level == 'E' then errors[#errors+1] = message end end
function vec3(x,y,z) return {x=x,y=y,z=z,set=function(self,a,b,c) self.x,self.y,self.z=a,b,c end} end
electrics={values={rpm=1000}}
v={data={information={name='Mock'},activeParts={},activePartsData={}}}
vehiclePath='vehicles/mock/' objectId=1
beamstate={damage=0,getPartDamageData=function() return {} end}
wd={name='FL',angularVelocity=1,radius=.3,dynamicRadius=.31,tireWidth=.23,downForceRaw=0,
 contactMaterialID1=-1,contactMaterialID2=4,contactDepth=0,lastSlip=0,lastSideSlip=0,slipEnergy=0,peakForce=0}
wheels={wheelRotators={wd}}
mail=''
obj={queueGameEngineLua=function() end,getLastMailbox=function(self,name) if name=='pitcrewLevel' then return 'test' elseif name=='pitcrewGame' then return mail else return '' end end,
 getPositionXYZ=function() return 1,2,3 end,getVelocityXYZ=function() return 0,0,0 end,
 getDirectionVector=function() return vec3(0,1,0) end,getDirectionVectorUp=function() return vec3(0,0,1) end,
 getInitialWidth=function() return 0 end,getInitialLength=function() return 0 end}
''')
bridge = lua.execute((folder / 'pitcrew.lua').read_text())
bridge.init()
packet = lua.table()
for name, size in re.findall(r'(\w+)\[(\d+)\]', bridge.getStructDefinition()):
    if name != 'magic':
        packet[name] = lua.table_from({i: 0 for i in range(int(size))})
fields = ['3', '1', 'test/timeTrial/mock', 'timeTrial', 'Mock race', '1'] + ['0'] * 14 + ['0', '-1', '2', '12']
assert len(fields) == 24
lua.globals().mail = '|'.join(fields)
bridge.fillStruct(packet, .1)
assert packet.magic == 'PCB8'
assert packet.observationFlags == 4 + 8  # width/length are fallback, never measured
assert packet.measuredBodyWidthM == 0 and packet.measuredBodyLengthM == 0
assert packet.vehicleWidth == 1.9 and packet.vehicleLength == 4.4
assert packet.nativeWheelCount == 1
assert packet.wheelObservationFlags[0] == 2047 and packet.wheelObservationFlags[1] == 0
assert packet.contactMaterial1Raw[0] == -1 and packet.contactMaterial2Raw[0] == 4
assert packet.nativeOnRoad == 0 and packet.nativeInvalidLap == -1 and packet.nativeSegment == 12

# Native zero values remain available; unsupported/nonfinite values lose only their own availability.
lua.execute('wd.dynamicRadius=0/0; wd.tireWidth=nil; wd.downForceRaw=0/0')
bridge.fillStruct(packet, .1)
assert packet.magic == 'PCB8'
assert packet.wheelObservationFlags[0] == 2047 - 4 - 8 - 512
assert packet.dynamicRadiusM[0] == 0 and packet.tyreWidthM[0] == 0 and packet.nativeWheelLoadN[0] == 0

# A stale game mailbox must not leave a current isOnRoad/invalid-lap verdict behind.
for _ in range(20):
    bridge.fillStruct(packet, .1)
assert packet.observationFlags == 8 and packet.nativeOnRoad == -1 and packet.nativeInvalidLap == -1

# Reinitialization remeasures body dimensions and remaps the actual wheel set.
lua.execute('obj.getInitialWidth=function() return 2.1 end; obj.getInitialLength=function() return 5.2 end; wheels.wheelRotators={}; mail=""')
bridge.init()
bridge.fillStruct(packet, .1)
assert packet.observationFlags == 1 + 2 + 8 and packet.nativeWheelCount == 0
assert packet.measuredBodyWidthM == 2.1 and packet.measuredBodyLengthM == 5.2
assert packet.wheelObservationFlags[0] == 0 and packet.contactMaterial2Raw[0] == -1
assert len(lua.globals().errors) == 0, list(lua.globals().errors.values())

# Load the actual game-engine script and obtain its version-3 mailbox from an explicit diagnostic state.
lua.execute('''
sent={}
be={getObjectCount=function() return 0 end,getPlayerVehicleID=function() return 1 end,
 sendToMailbox=function(self,name,value) sent[name]=value end}
''')
game = lua.execute((folder / 'pitcrew_game.lua').read_text())
race = lua.table_from({'time': 2, 'lapCount': 2, 'states': lua.table_from({1: lua.table_from({'startTime': 0, 'active': True, 'isOnRoad': False, 'invalidLap': True, 'placement': 3, 'currentSegments': lua.table_from([17])})})})
game.onRaceStarted(lua.table_from({'race': race}))
game.onUpdate(.1)
message = lua.globals().sent['pitcrewGame'].split('|')
assert message[0] == '4' and len(message) == 29
assert message[20:24] == ['0', '1', '3', '17']
assert message[24:] == ['0', '-1.0000', '-1.0000', '0', '0']
print('PASS: actual Lua PCB8 fill, PCB7 observations, unavailable/NaN values, fallback dimensions, stale context, wheel remap and native mailbox-v4 diagnostics')
