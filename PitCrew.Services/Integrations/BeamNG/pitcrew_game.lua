-- PitCrew-koppeling voor BeamNG.drive: de stand van het spel
--
-- Het telemetrieprotocol (pitcrew.lua) draait in het voertuig en weet alleen wat de auto doet.
-- Missies, rallyproeven en laadschermen bestaan alleen in de game-engine. Dit script draait daar,
-- en zet tien keer per seconde de stand in een mailbox; het protocol in het voertuig leest die en
-- stuurt hem mee in het pakket (PCB4).
--
-- Geladen door scripts/pitcrew/modScript.lua zodra de mod actief is.
-- Dit script leest alleen: het verandert niets aan het spel, de missie of de proef. Alles loopt via
-- pcall: een fout hier mag nooit het spel of het rijden verstoren.
--
-- Uit de game-code van 0.39 (lua/ge/extensions/gameplay/...):
--   missions/missionManager.lua  getForegroundMissionId(), isCurrentlyProcessingStep() (missie start of stopt)
--   missions/missions.lua        getMissionById(id).missionType / .name
--   rally.lua                    getRallyManager():getActiveStageData(): currentSSTime (s, op 0,1),
--                                isActive, isComplete, completion.distPct (0..1), completion.totalDistM
--   hooks                        onRallySessionStart, onRaceStarted (een (her)start), onRallyVehicleRecovery,
--                                onRacePathnodeReached (een controlepunt)
--   race/race.lua                de race uit onRaceStarted: race.time, race.lapCount, path.config.closed,
--                                states[speler]: currentLap, historicTimes (per ronde endTime en duration),
--                                startTime, active, complete. Voor Time Trials en andere missies met ronden.
--   rally/rallyManager.lua       getLastPlayedPacenote(): de laatste notitie die de navigator voorlas;
--                                de tekst uit currentStructuredContentOutput() (bv. "left 4 tightens").
--
-- Het bericht: velden gescheiden door "|" (die komt in namen niet voor; voor de zekerheid vervangen):
--   3|teller|missie-id|missietype|missienaam|vlaggen|proeftijd|afstand|lengte|start-nr|herstellingen|controlepunten
--    |racetijd|rondetijd|vorige ronde|ronden klaar|ronden totaal|racevlaggen|notitie|notitie-nr
--    |isOnRoad|invalidLap|placement|eerste-segment (-1 onbekend; diagnostiek, geen universele strafregel)
--    |replay-vlaggen|beeldtijd|afspeelsnelheid|clip-serienummer|focusvoertuig-id (mailboxversie 4, PCB8)
-- vlaggen: 1 missie actief, 2 missie start of stopt (laadscherm), 4 rallyproef bekend, 8 proefklok loopt,
--          16 proef uitgereden, 32 scenario (oude stijl, of Time Trials)
-- racevlaggen: 1 race van de speler bekend, 2 rondcircuit (gesloten), 4 uitgereden, 8 loopt
--
-- Daarnaast, in de mailbox "pitcrewProps", eens per seconde de id's van voertuigen die geen auto zijn:
-- rekwisieten en aanhangers (info.json "Type": "Prop" of "Trailer" - hooibalen, pionnen, vangrails,
-- rallyvlaggen, de loopfiguur). Het protocol telt die niet als andere auto: een hooibaal langs de
-- proef is geen tandempartner. BeamNG's eigen verkeer telt ook alleen Car, Truck, Automation en Traffic
-- (getAllVehiclesByType in ge_utils.lua). Zonder type (een mod) beslist de naam.

local M = {}

local MAILBOX = "pitcrewGame"
local INTERVAL = 0.1
local PROPS_MAILBOX = "pitcrewProps"
local PROPS_INTERVAL = 1
local NOT_A_CAR_TYPES = { Prop = true, Trailer = true }
-- Alleen voor voertuigen zonder type (mods). Specifieke woorden: een mod-auto met "box" of "log" in de naam
-- moet een auto blijven.
local PROP_WORDS = { "haybale", "hay_bale", "bale", "cone", "barrier", "barrel", "bollard", "crate", "ramp",
  "rallyflag", "rallysign", "rallytape", "tirestack", "tirewall", "roadsign", "delineator" }

local timer = 0
local propsTimer = 0
local propsFailed = false
local counter = 0
local serial, recoveries, checkpoints = 0, 0, 0
local failed, logged = false, false
-- De race van de speler (uit onRaceStarted) en de laatst voorgelezen notitie.
local race = nil
local lastNote, noteText, noteSerial = nil, "", 0
local replaySerial, replayFile, wasPlayback = 0, nil, false

local function clean(value)
  if type(value) ~= "string" then return "" end
  return (value:gsub("[|\r\n]", " "))
end

local function num(value)
  if type(value) == "number" and value == value then return value end
  return 0
end

local function optionalInteger(value)
  if type(value) == "number" and value >= 0 and value <= 2147483647 and value == math.floor(value) then return value end
  return -1
end

local function missionState()
  local mm = gameplay_missions_missionManager
  if not mm then return "", "", "", false end
  local transition = mm.isCurrentlyProcessingStep and mm.isCurrentlyProcessingStep() and true or false
  local id = mm.getForegroundMissionId and mm.getForegroundMissionId() or nil
  if type(id) ~= "string" or id == "" then return "", "", "", transition end
  local mission = gameplay_missions_missions and gameplay_missions_missions.getMissionById
    and gameplay_missions_missions.getMissionById(id) or nil
  local missionType = mission and mission.missionType or ""
  local name = mission and mission.name or ""
  if type(name) == "string" and name ~= "" and core_locales and core_locales.translate then
    local ok, translated = pcall(core_locales.translate, name, name)
    if ok and type(translated) == "string" then name = translated end
  end
  return id, missionType, name, transition
end

local function stageState()
  if not (gameplay_rally and gameplay_rally.getRallyManager) then return nil end
  local rm = gameplay_rally.getRallyManager()
  if not (rm and rm.getActiveStageData) then return nil end
  -- getActiveStageData kan zonder route of voertuig fouten geven: dan geen proef.
  local ok, data = pcall(rm.getActiveStageData, rm)
  if not ok or type(data) ~= "table" then return nil end
  local completion = type(data.completion) == "table" and data.completion or {}
  local length = num(completion.totalDistM)
  if length <= 0 then return nil end
  return {
    time = num(data.currentSSTime),
    distance = num(completion.distPct) * length,
    length = length,
    active = data.isActive == true,
    complete = data.isComplete == true,
  }
end

-- Tekst van een notitie zoals de navigator hem leest; bij twijfel de naam.
local function pacenoteText(note)
  local ok, parts = pcall(function() return note:currentStructuredContentOutput() end)
  if ok and type(parts) == "table" and #parts > 0 then
    local words = {}
    for i = 1, #parts do
      if type(parts[i]) == "string" and parts[i] ~= "" then words[#words + 1] = parts[i] end
    end
    if #words > 0 then return table.concat(words, " ") end
  end
  local okFree, free = pcall(function() return note:getNoteFieldFreeform() end)
  if okFree and type(free) == "string" and free ~= "" then return free end
  return type(note.name) == "string" and note.name or ""
end

local function playedPacenote()
  if not (gameplay_rally and gameplay_rally.getRallyManager) then return nil end
  local rm = gameplay_rally.getRallyManager()
  if not (rm and rm.getLastPlayedPacenote) then return nil end
  return rm:getLastPlayedPacenote()
end

local function updatePacenote()
  local note = playedPacenote()
  if note == nil or note == lastNote then return end
  lastNote = note
  noteSerial = noteSerial + 1
  local ok, text = pcall(pacenoteText, note)
  noteText = ok and text or ""
end

-- Ronden van de speler in de race: racetijd, tijd in deze ronde, vorige ronde, klaar en totaal.
local function raceState()
  if not race or type(race.states) ~= "table" then return nil end
  local vid = be and be.getPlayerVehicleID and be:getPlayerVehicleID(0) or nil
  local state = vid and race.states[vid] or nil
  if type(state) ~= "table" then return nil end
  local laps = type(state.historicTimes) == "table" and #state.historicTimes or 0
  local last = laps > 0 and state.historicTimes[laps] or nil
  local time = num(race.time)
  local lapStart = last and num(last.endTime) or num(state.startTime)
  local flags = 1
  local closed = race.path and race.path.config and race.path.config.closed
  if closed then flags = flags + 2 end
  if state.complete then flags = flags + 4 end
  if state.active and not state.complete then flags = flags + 8 end
  return {
    time = time,
    lapTime = state.complete and 0 or math.max(0, time - lapStart),
    lastLap = last and num(last.duration) or 0,
    laps = laps,
    lapCount = math.max(1, num(race.lapCount)),
    flags = flags,
    -- Preserve availability. In this shipped build isOnRoad is diagnostic and its off-track penalty call is disabled.
    nativeOnRoad = type(state.isOnRoad) == "boolean" and (state.isOnRoad and 1 or 0) or -1,
    nativeInvalidLap = type(state.invalidLap) == "boolean" and (state.invalidLap and 1 or 0) or -1,
    nativePlacement = optionalInteger(state.placement),
    nativeSegment = optionalInteger(type(state.currentSegments) == "table" and state.currentSegments[1]),
  }
end

-- Native source: shipped core/replay.lua exports state.state, paused, framePositionSeconds, positionSeconds,
-- speed and loadedFile. Clip time is not race time. Send a serial instead of a filename/path.
local function replayState()
  local state = core_replay and core_replay.state
  if type(state) ~= "table" or type(state.state) ~= "string" or state.state == "" then
    return { flags = 0, position = -1, speed = -1, serial = replaySerial, focus = 0 }
  end
  local active = state.state == "playback"
  if active and (not wasPlayback or state.loadedFile ~= replayFile) then replaySerial = replaySerial + 1 end
  wasPlayback, replayFile = active, state.loadedFile
  local flags = 1 + (active and 2 or 0) + (active and state.paused == true and 4 or 0)
  local function available(value) return type(value) == "number" and value == value and value >= 0 and value < math.huge end
  local position = available(state.framePositionSeconds) and state.framePositionSeconds or state.positionSeconds
  if active and available(position) then flags = flags + 8 else position = -1 end
  local speed = state.speed
  if active and available(speed) then flags = flags + 16 else speed = -1 end
  local focus = be and be.getPlayerVehicleID and be:getPlayerVehicleID(0) or nil
  focus = optionalInteger(focus)
  if focus >= 0 then flags = flags + 32 else focus = 0 end
  return { flags = flags, position = position, speed = speed, serial = replaySerial, focus = focus }
end

local function build()
  local id, missionType, name, transition = missionState()
  local flags = 0
  if id ~= "" then flags = flags + 1 end
  if transition then flags = flags + 2 end
  local stage = id ~= "" and stageState() or nil
  if stage then
    flags = flags + 4
    if stage.active then flags = flags + 8 end
    if stage.complete then flags = flags + 16 end
  end
  if scenario_scenarios and scenario_scenarios.getScenario and scenario_scenarios.getScenario() then
    flags = flags + 32
  end
  local okRace, r = pcall(raceState)
  if not okRace then r = nil end
  if stage then pcall(updatePacenote) end
  local okReplay, replay = pcall(replayState)
  if not okReplay then replay = { flags = 0, position = -1, speed = -1, serial = replaySerial, focus = 0 } end
  counter = counter + 1
  return string.format("4|%d|%s|%s|%s|%d|%.3f|%.1f|%.1f|%d|%d|%d|%.3f|%.3f|%.3f|%d|%d|%d|%s|%d|%d|%d|%d|%d|%d|%.4f|%.4f|%d|%d",
    counter, clean(id), clean(missionType), clean(name), flags,
    stage and stage.time or 0, stage and stage.distance or 0, stage and stage.length or 0,
    serial, recoveries, checkpoints,
    r and r.time or 0, r and r.lapTime or 0, r and r.lastLap or 0, r and r.laps or 0,
    r and math.floor(r.lapCount) or 0, r and r.flags or 0,
    clean(stage and noteText or ""), noteSerial,
    r and r.nativeOnRoad or -1, r and r.nativeInvalidLap or -1,
    r and r.nativePlacement or -1, r and r.nativeSegment or -1,
    replay.flags, replay.position, replay.speed, replay.serial, replay.focus)
end

-- Geen auto: type Prop of Trailer; zonder type (een mod) een naam die op een rekwisiet lijkt.
local function isNotACar(veh)
  local jbeam = veh.jbeam or veh.JBeam
  if type(jbeam) ~= "string" or jbeam == "" then return false end
  local vtype = nil
  if core_vehicles and core_vehicles.getModel then
    local ok, model = pcall(core_vehicles.getModel, jbeam)
    if ok and type(model) == "table" and type(model.model) == "table" then vtype = model.model.Type end
  end
  if type(vtype) == "string" and vtype ~= "" then return NOT_A_CAR_TYPES[vtype] == true end
  local name = string.lower(jbeam)
  for i = 1, #PROP_WORDS do
    if string.find(name, PROP_WORDS[i], 1, true) then return true end
  end
  return false
end

local function buildProps()
  local ids = {}
  if be and be.getObjectCount then
    for i = 0, be:getObjectCount() - 1 do
      local veh = be:getObject(i)
      if veh and isNotACar(veh) then ids[#ids + 1] = tostring(veh:getId()) end
    end
  end
  return table.concat(ids, ",")
end

local function updateProps(dtReal)
  if propsFailed then return end
  propsTimer = propsTimer - (dtReal or 0)
  if propsTimer > 0 then return end
  propsTimer = PROPS_INTERVAL
  local ok, result = pcall(buildProps)
  if ok then
    ok, result = pcall(function() be:sendToMailbox(PROPS_MAILBOX, result) end)
  end
  if not ok then
    propsFailed = true
    log("E", "pitcrew", "PitCrew herkent rekwisieten niet meer: " .. tostring(result))
  end
end

local function onUpdate(dtReal)
  updateProps(dtReal)
  if failed then return end
  timer = timer - (dtReal or 0)
  if timer > 0 then return end
  timer = INTERVAL
  local ok, result = pcall(build)
  if ok then
    ok, result = pcall(function() be:sendToMailbox(MAILBOX, result) end)
  end
  if not ok then
    failed = true
    if not logged then
      logged = true
      log("E", "pitcrew", "PitCrew leest de spelstand niet meer: " .. tostring(result))
    end
  end
end

-- Een nieuwe (of herstarte) proef: tellers opnieuw. De rallymanager vergeet zijn laatste notitie niet
-- bij een herstart (alleen bij het aanmaken): die geldt als al gezien, tot de navigator een nieuwe leest.
local function newStage()
  serial = serial + 1
  recoveries, checkpoints = 0, 0
  local ok, note = pcall(playedPacenote)
  lastNote, noteText = ok and note or nil, ""
end

M.onUpdate = onUpdate
M.onRallySessionStart = newStage
M.onRaceStarted = function(data)
  -- Alleen een race waarin de speler meerijdt.
  local vid = be and be.getPlayerVehicleID and be:getPlayerVehicleID(0) or nil
  if type(data) == "table" and type(data.race) == "table" and type(data.race.states) == "table"
      and vid and data.race.states[vid] then
    race = data.race
  end
  newStage()
end
M.onRaceAborted = function() race = nil end
-- Iets erbij of eraf gehaald: de lijst van rekwisieten meteen bijwerken.
M.onVehicleSpawned = function() propsTimer = 0 end
M.onVehicleDestroyed = function() propsTimer = 0 end
M.onRallyVehicleRecovery = function() recoveries = recoveries + 1 end
M.onRacePathnodeReached = function() checkpoints = checkpoints + 1 end
M.onAnyMissionChanged = function(state)
  if state == "stopped" then
    recoveries, checkpoints = 0, 0
    race = nil
    lastNote, noteText = nil, ""
  end
end

return M
