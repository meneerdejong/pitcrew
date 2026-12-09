"""Runs the PitCrew BeamNG mod scripts in LuaJIT against stand-ins for the game (no BeamNG needed).

  python tools/beamng-test/lua_mod_test.py      (needs: pip install lupa)

Checks:
- pitcrew_game.lua (game engine): the mailbox message for free roam, a rally stage (running, finished),
  a mission that is loading, the hooks (restart, recovery, checkpoint), the co-driver's pacenote, a time
  trial (laps from the race of onRaceStarted), and that an error in the game
  (a rally manager that throws) does not escape.
- pitcrew.lua (vehicle protocol): reads that mailbox into the PCB8 fields, forgets a stale message,
  and the struct adds up to the size PitCrew reads (BeamNGPacket.SizeWithReplay).
"""
import os
import re
import sys

import lupa  # noqa: F401  (pip install lupa)

HERE = os.path.dirname(os.path.abspath(__file__))
MOD = os.path.join(HERE, "..", "..", "PitCrew.Services", "Integrations", "BeamNG")
results = []


def check(ok, what):
    results.append(ok)
    print(("OK   " if ok else "FAIL ") + what)


def runtime():
    # BeamNG runs LuaJIT 2.1 (Lua 5.1): test in that, not in lupa's default Lua 5.4.
    from lupa import luajit21
    r = luajit21.LuaRuntime(unpack_returned_tuples=True)
    assert r.eval("jit and jit.version"), "no LuaJIT"
    return r


def read(name):
    with open(os.path.join(MOD, name), encoding="utf-8") as f:
        return f.read()


# ── game engine side ─────────────────────────────────────────────────────────
lua = runtime()
lua.execute("""
  mailbox = {}
  logs = {}
  be = { sendToMailbox = function(self, name, msg) mailbox[name] = msg end }
  function log(level, tag, msg) table.insert(logs, level .. ' ' .. msg) end
  missionId = nil
  processing = false
  gameplay_missions_missionManager = {
    getForegroundMissionId = function() return missionId end,
    isCurrentlyProcessingStep = function() return processing end,
  }
  gameplay_missions_missions = { getMissionById = function(id)
    return { missionType = 'rallyStage', name = 'missions.backroads.name' } end }
  core_locales = { translate = function(key, fallback) return 'SS Backroads | Stage' end }
  stage = nil
  throwing = false
  local rm = { getActiveStageData = function(self)
    if throwing then error('no driveline') end
    return stage end }
  note = nil
  rm.getLastPlayedPacenote = function(self) return note end
  gameplay_rally = { getRallyManager = function() return rm end }
  playerVid = 42
  be.getPlayerVehicleID = function(self, i) return playerVid end
  function makeNote(words)
    return { name = 'Pacenote 7', currentStructuredContentOutput = function(self) return words end }
  end
""")
M = lua.execute(read("pitcrew_game.lua"))
mail = lambda: lua.eval("mailbox.pitcrewGame")


def fields():
    return mail().split("|")


M.onUpdate(0.2)
f = fields()
check(f[0] == "4" and f[2] == "" and int(f[5]) == 0 and len(f) == 29, f"free roam: no mission, flags 0 ({mail()})")
check(int(f[17]) == 0 and f[18] == "" and f[19] == "0", "free roam: no race, no pacenote")

lua.execute("processing = true")
M.onUpdate(0.2)
check(int(fields()[5]) == 2, f"mission loading: flag 2 ({mail()})")

lua.execute("""processing = false; missionId = 'east_coast_usa/rallyStage/001-backroads'
  stage = { currentSSTime = 83.4, isActive = true, isComplete = false,
            completion = { distPct = 0.25, totalDistM = 5400 } }""")
M.onRallySessionStart()
M.onRacePathnodeReached({})
M.onRacePathnodeReached({})
M.onRallyVehicleRecovery("road")
M.onUpdate(0.2)
f = fields()
check(f[2] == "east_coast_usa/rallyStage/001-backroads" and f[3] == "rallyStage" and f[4] == "SS Backroads   Stage",
      f"rally stage: mission id, type, name without the bar ({f[2]}, {f[3]}, '{f[4]}')")
check(int(f[5]) == 1 + 4 + 8 and float(f[6]) == 83.4 and float(f[7]) == 1350.0 and float(f[8]) == 5400.0,
      f"rally stage running: flags {f[5]}, time {f[6]}, distance {f[7]}, length {f[8]}")
check(f[9:12] == ["1", "1", "2"], f"start 1, one recovery, two checkpoints ({f[9:12]})")

lua.execute("note = makeNote({'left', '4', 'tightens'})")
M.onUpdate(0.2)
f = fields()
check(f[18] == "left 4 tightens" and f[19] == "1", f"pacenote read by the co-driver: '{f[18]}' (#{f[19]})")
M.onUpdate(0.2)
check(fields()[19] == "1", "the same pacenote: same number")
lua.execute("note = { name = 'Pacenote 8', currentStructuredContentOutput = function() error('no phrases') end }")
M.onUpdate(0.2)
f = fields()
check(f[18] == "Pacenote 8" and f[19] == "2", f"a pacenote without text: its name ('{f[18]}')")

M.onRaceStarted({})
M.onUpdate(0.2)
check(fields()[9:12] == ["2", "0", "0"] and fields()[18] == "", f"restart: new start number, counters and pacenote cleared ({fields()[9:12]})")
lua.execute("note = makeNote({'right', '3'})")
M.onUpdate(0.2)
check(fields()[18] == "right 3", f"after the restart the next call counts again ('{fields()[18]}')")

lua.execute("stage.isActive = false; stage.isComplete = true; stage.currentSSTime = 326.0; stage.completion.distPct = 1")
M.onUpdate(0.2)
f = fields()
check(int(f[5]) == 1 + 4 + 16 and float(f[6]) == 326.0 and float(f[7]) == 5400.0, f"finished: flags {f[5]}, time {f[6]}")

M.onUpdate(0.05)
check(fields()[1] == f[1], "not more often than every 0.1 s")

lua.execute("throwing = true")
M.onUpdate(0.2)
f = fields()
check(int(f[5]) == 1 and float(f[8]) == 0.0, f"rally manager throws: mission known, no stage ({mail()})")
lua.execute("gameplay_rally = nil; gameplay_missions_missionManager = nil")
M.onUpdate(0.2)
check(int(fields()[5]) == 0, "no mission manager at all: an empty state, no error")
check(lua.eval("#logs") == 0, "nothing logged as an error")

# A time trial: the race from onRaceStarted, laps from historicTimes.
lua.execute("""
  gameplay_missions_missionManager = { getForegroundMissionId = function() return 'utah/timeTrial/002-loop' end,
    isCurrentlyProcessingStep = function() return false end }
  gameplay_missions_missions = { getMissionById = function(id) return { missionType = 'timeTrial', name = 'Utah Loop' } end }
  gameplay_rally = nil
  myRace = { time = 130.5, lapCount = 3, path = { config = { closed = true } }, states = {} }
  myRace.states[42] = { active = true, complete = false, startTime = 2.0,
    historicTimes = { { endTime = 64.0, duration = 62.0 }, { endTime = 125.0, duration = 61.0 } } }
  otherRace = { time = 5, lapCount = 1, path = { config = {} }, states = { [7] = {} } }
""")
M.onRaceStarted(lua.eval("{ race = myRace }"))
M.onRaceStarted(lua.eval("{ race = otherRace }"))  # a race without the player: ignored
M.onUpdate(0.2)
f = fields()
check(f[3] == "timeTrial" and float(f[12]) == 130.5 and float(f[13]) == 5.5 and float(f[14]) == 61.0,
      f"time trial: race {f[12]} s, this lap {f[13]} s, last lap {f[14]} s")
check(f[15:18] == ["2", "3", str(1 + 2 + 8)], f"two laps of three done, circuit, running ({f[15:18]})")
lua.execute("myRace.states[42].complete = true; myRace.states[42].active = false")
M.onUpdate(0.2)
check(int(fields()[17]) == 1 + 2 + 4 and float(fields()[13]) == 0.0, f"time trial finished: flags {fields()[17]}")
M.onAnyMissionChanged("stopped")
M.onUpdate(0.2)
check(int(fields()[17]) == 0, "mission stopped: the race is forgotten")
check(lua.eval("#logs") == 0, "still nothing logged as an error")

# Vehicles that are not cars: by info.json Type, or by name for a mod without a type.
lua.execute("""
  local function veh(id, jbeam) return { jbeam = jbeam, getId = function(self) return id end } end
  world = { veh(10, 'bx'), veh(11, 'haybale'), veh(12, 'cones'), veh(13, 'dryvan'), veh(14, 'modded_bale_pack'),
            veh(15, 'my_box_truck'), veh(16, 'unicycle') }
  be.getObjectCount = function(self) return #world end
  be.getObject = function(self, i) return world[i + 1] end
  local types = { bx = 'Car', haybale = 'Prop', cones = 'Prop', dryvan = 'Trailer', unicycle = 'Prop' }
  core_vehicles = { getModel = function(key) return { model = { Type = types[key] } } end }
""")
M.onVehicleSpawned(11)
M.onUpdate(0.05)
props = lua.eval("mailbox.pitcrewProps")
check(props == "11,12,13,14,16",
      f"not cars: hay bale, cones, trailer, a mod bale by its name, the walking figure; cars stay ({props})")
ge_message_finished = ("2|77|east_coast_usa/rallyStage/001-backroads|rallyStage|SS Backroads Stage|21|326.000|5400.0|5400.0|2|1|9"
                       "|326.000|0.000|326.000|1|1|5|square right don't cut|14")

# ── vehicle side ─────────────────────────────────────────────────────────────
veh = runtime()
veh.execute("""
  logs = {}
  function log(level, tag, msg) table.insert(logs, level .. ' ' .. msg) end
  mail = {}
  obj = {
    getLastMailbox = function(self, name) return mail[name] or '' end,
    queueGameEngineLua = function(self, cmd) end,
    getPositionXYZ = function(self) return 1, 2, 3 end,
    getVelocityXYZ = function(self) return 0, 0, 0 end,
    getDirectionVector = function(self) return { x = 0, y = 1, z = 0 } end,
    getDirectionVectorUp = function(self) return { x = 0, y = 0, z = 1 } end,
  }
  function vec3(x, y, z) return { x = x, y = y, z = z, set = function(s, a, b, c) s.x, s.y, s.z = a, b, c end } end
  electrics = { values = { rpm = 1000, maxrpm = 7000, gearIndex = 2, throttle = 0.5, brake = 0,
    clutch = 0, parkingbrake = 0, steering_input = 0.1, fuel = 0.5, fuelVolume = 20, fuelCapacity = 40 } }
  wheels = { wheelRotators = {} }
  v = { data = { information = { name = 'BX' } } }
  vehiclePath = 'vehicles/bx/'
  objectId = 7
  function newStruct()
    return { wheelAngularVelocity = {}, wheelRadius = {}, brakeTemp = {}, wheelLoad = {} }
  end
""")
P = veh.execute(read("pitcrew.lua"))
P.init()


def fill(dt):
    o = veh.eval("newStruct()")
    for name, size in re.findall(r'(\w+)\[(\d+)\]', P.getStructDefinition()):
        if name != 'magic':
            o[name] = veh.table_from({i: 0 for i in range(int(size))})
    P.fillStruct(o, dt)
    return o


o = fill(0.016)
check(o.magic == "PCB8" and o.missionId == "" and o.gameFlags == 0, f"no message yet: PCB8 with an empty game state ({o.magic}, {o.gameFlags})")

veh.globals().mail["pitcrewGame"] = ge_message_finished
o = fill(0.2)
check(o.missionId == "east_coast_usa/rallyStage/001-backroads" and o.missionType == "rallyStage" and o.missionName == "SS Backroads Stage",
      f"mailbox read: {o.missionId} / {o.missionType} / {o.missionName}")
check(o.gameFlags == 21 and abs(o.stageTime - 326.0) < 1e-6 and o.stageDistance == 5400.0 and o.stageLength == 5400.0,
      f"stage fields: flags {o.gameFlags}, time {o.stageTime}, distance {o.stageDistance}, length {o.stageLength}")
check(o.stageSerial == 2 and o.recoveries == 1 and o.checkpoints == 9, "start number, recoveries, checkpoints")
check(o.magic == "PCB8" and o.lapsCompleted == 1 and o.lapCount == 1 and o.raceFlags == 5 and abs(o.lastLapTime - 326.0) < 1e-6,
      f"race fields: {o.lapsCompleted}/{o.lapCount}, flags {o.raceFlags}, last {o.lastLapTime}")
check(o.pacenote == "square right don't cut" and o.pacenoteSerial == 14, f"pacenote: '{o.pacenote}' #{o.pacenoteSerial}")

# The same message for longer than 1.5 s: the game-engine script stopped; forget it.
for _ in range(12):
    o = fill(0.2)
check(o.missionId == "" and o.gameFlags == 0 and o.stageTime == 0, f"stale message forgotten ({o.gameFlags})")
veh.globals().mail["pitcrewGame"] = ge_message_finished.replace("|77|", "|78|")
o = fill(0.2)
check(o.gameFlags == 21, "a new message counts again")
veh.globals().mail["pitcrewGame"] = "garbage"
o = fill(0.2)
check(o.gameFlags == 0 and o.magic == "PCB8", "garbage in the mailbox: empty game state, packet still sent")
check(veh.eval("#logs") in (0, 1), f"at most the damage measurement logs (no beamstate in this stand-in): {list(veh.eval('logs').values())}")

# The nearest other vehicle: a hay bale 2 m away is skipped, the car 15 m away counts.
veh.execute("""
  obj.getVelocityXYZ = function(self) return 0, 15, 0 end
  obj.castRayStatic = function(self, pos, dir, maxDist) return maxDist end
  obj.getInitialWidth = function(self) return 1.8 end
  obj.getInitialLength = function(self) return 4.2 end
  mapmgr = { getObjects = function() return {
    [11] = { id = 11, pos = { x = 1, y = 4, z = 3 }, vel = { x = 0, y = 0, z = 0 } },
    [10] = { id = 10, pos = { x = 1, y = 17, z = 3 }, vel = { x = 0, y = 14, z = 0 },
             dirVec = { x = 0, y = 1, z = 0 } } } end }
  mail.pitcrewProps = '11,12'
""")
P.init()
for _ in range(80):  # past the one-second housekeeping, which reads the list
    o = fill(0.02)
check(o.otherCount == 1 and 9 < o.otherGap < 12, f"hay bale skipped: {o.otherCount} other vehicle, gap {o.otherGap:.1f} m to the car")
veh.execute("mail.pitcrewProps = ''")
for _ in range(80):
    o = fill(0.02)
check(o.otherCount == 2 and o.otherGap < 1, f"without the list the bale counts again ({o.otherCount}, gap {o.otherGap:.1f} m)")

# ── the struct adds up ───────────────────────────────────────────────────────
struct = P.getStructDefinition()
size = 0
for line in struct.splitlines():
    line = line.split("//")[0].strip().rstrip(";")
    if not line:
        continue
    typ, rest = line.split(None, 1)
    for name in [n.strip() for n in rest.split(",")]:
        m = re.match(r"(\w+)(?:\[(\d+)\])?", name)
        count = int(m.group(2)) if m.group(2) else 1
        size += count * (1 if typ == "char" else 4)
cs = open(os.path.join(HERE, "..", "..", "PitCrew.Core", "SharedMemory", "BeamNGPacket.cs"), encoding="utf-8").read()
expected = int(re.search(r"SizeWithReplay = (\d+)", cs).group(1)) if "SizeWithReplay" in cs else -1
check(size == expected, f"struct is {size} bytes, PitCrew reads {expected}")

print("ALL GOOD" if all(results) else f"{results.count(False)} FAILED")
sys.exit(0 if all(results) else 1)
