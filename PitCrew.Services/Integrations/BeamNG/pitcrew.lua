-- PitCrew-koppeling voor BeamNG.drive
--
-- Stuurt de telemetrie van de auto waar de speler in zit naar PitCrew, 60 keer per
-- seconde, als UDP-pakket "PCB8" naar 127.0.0.1:4580. Alleen naar deze computer.
--
-- Sinds PCB2 meet de koppeling ook de ruimte om de auto heen: met korte stralen naar
-- de vaste wereld (muren, vangrails, bomen) en met de positie van de andere voertuigen.
-- PitCrew geeft daar driftpunten voor - rakelings langs een muur, of dicht op de auto
-- voor je in een tandem.
--
-- BeamNG laadt dit bestand als eigen protocol (lua/vehicle/protocols/) zodra onder
-- Options > Other > Protocols de optie "Other protocols" aan staat.
--
-- Dit script leest alleen: het verandert niets aan het voertuig of het spel.
-- Een fout hierin mag het rijden nooit verstoren, dus alles loopt via pcall, en
-- het pakketlabel "PCB8" wordt pas als laatste gezet: een half gevuld pakket heeft
-- geen label en wordt door PitCrew genegeerd. Meten kan het duurste onderdeel zijn:
-- dat zit in een eigen pcall en gaat na een fout definitief uit, zodat de telemetrie
-- blijft lopen ook als een level of voertuig zich anders gedraagt dan verwacht.
--
-- Sinds PCB3 ook de wielen en de schade per onderdeel: welke wielen de grond raken (luchttijd,
-- wheelies en flips voor de destructie-modus met monstertrucks), welke wielen eraf liggen of
-- lek zijn, hoeveel van de auto kapot is, welke plaatwerkdelen eraf liggen (een verloren
-- bumper tijdens een drift scoort) en of de ophanging of besturing geraakt is (een wiel uit
-- het lood beeindigt een drift als crash).
--
-- Sinds PCB4 ook de stand van het spel: welke missie loopt (bv. een rallyproef), of een missie
-- start of stopt (laadscherm), en bij een rallyproef de officiele proeftijd, de afstand en de lengte.
-- Die stand kent alleen de game-engine; pitcrewGame.lua (lua/ge/extensions) zet hem tien keer per
-- seconde in de mailbox "pitcrewGame" en dit protocol stuurt hem mee.
--
-- Sinds PCB5 ook de ronden van de speler in een race van het spel (Time Trials en andere missies
-- met ronden: racetijd, tijd in deze ronde, vorige ronde, ronden klaar en totaal) en bij een
-- rallyproef de laatste notitie die de navigator voorlas (bv. "left 4 tightens").
--
-- Sinds PCB6 ook de schade die deze auto bij andere auto's aanricht: een monstertruck die een auto platrijdt
-- sloopt de ander, niet zichzelf. Elk voertuig meldt de game-engine zijn eigen schade en welke voertuigen hem
-- raken; mapmgr levert dat hier af. Wat een ander erbij krijgt terwijl hij ons raakt, of vlak daarna (het blik
-- veert na, hij rolt nog door), komt op onze naam. Zo rekent BeamNG's eigen verkeer ook
-- (lua/ge/extensions/gameplay/traffic/vehicle.lua, checkCollisions).
--
-- Pakketindeling (little-endian, alle velden 4 bytes breed, dus geen opvulling):
-- zie getStructDefinition hieronder; PitCrew leest precies dezelfde volgorde
-- (PitCrew.Core/SharedMemory/BeamNGPacket.cs). Wijzig je iets, verhoog dan het
-- versienummer in het label (PCB8) en pas beide kanten aan. PitCrew leest PCB1 tot PCB7
-- ook nog, zodat een oudere koppeling blijft werken - zonder wat er later bij kwam.

local M = {}

local ADDRESS = "127.0.0.1"
local PORT = 4580
local UPDATE_RATE = 60
local LEVEL_MAILBOX = "pitcrewLevel"
local GAME_MAILBOX = "pitcrewGame"
-- Id's van voertuigen die geen auto zijn (hooibalen, pionnen, aanhangers ...), van pitcrewGame.lua.
local PROPS_MAILBOX = "pitcrewProps"
-- De spelstand: zo vaak lezen, en na zo lang zonder nieuw bericht vergeten (het script in de
-- game-engine is weg of gestopt; een oude "proef loopt" mag niet blijven hangen).
local GAME_INTERVAL = 0.1
local GAME_STALE = 1.5

-- Meten: hoe ver we om de auto heen kijken en vanaf welke snelheid. Stilstaand in de
-- garage hoeft er niets gemeten te worden.
local SENSE_RANGE = 6
local SENSE_MIN_SPEED = 3
-- De hoeken waaronder we naar de vaste wereld kijken (graden vanaf de neus, + is rechts).
-- Ook recht vooruit en naar achteren: dwars door een bocht is de neus niet de rijrichting.
local SENSE_ANGLES = { 0, 45, 90, 135, 180, -135, -90, -45 }
-- Verder dan dit is een ander voertuig geen tandem meer, en rekenen we niet verder.
local OTHER_RANGE = 60

-- Schade per onderdeel: vijf keer per seconde is genoeg (het gaat om gebeurtenissen, niet
-- om een meting per frame), en langs alle onderdelen lopen is niet gratis.
local DAMAGE_INTERVAL = 0.2
-- beamstate.getPartDamageData geeft per onderdeel 0..1. Een plaatwerkdeel vanaf LOST_LEVEL
-- is kapot of los (vanaf 1% gebroken beams zet BeamNG het op 1); DAMAGED_LEVEL telt als
-- zichtbare schade; vanaf AXLE_LEVEL hoort een beschadigd ophangdeel bij een as.
local LOST_LEVEL = 0.95
local DAMAGED_LEVEL = 0.25
local AXLE_LEVEL = 0.05
-- Een wiel raakt de grond vanaf deze kracht (N); in de lucht is het nul.
local CONTACT_FORCE = 50

-- Schade bij anderen (PCB6): tien keer per seconde kijken, en wat een ander tot DEALT_AFTER s na het laatste contact
-- aan schade oploopt is van ons. Een auto met HIT_DAMAGE van onze schade is geraakt, met WRECK_DAMAGE total loss.
-- De eenheid is beamstate.damage, die elk voertuig zelf meldt: BeamNG's verkeer noemt 500 al flinke schade, de
-- bezorgmissies kleuren vanaf 5000 rood.
local DEALT_INTERVAL = 0.1
local DEALT_AFTER = 1.0
local HIT_DAMAGE = 500
local WRECK_DAMAGE = 10000

-- Woorden in de naam van een onderdeel (de naam uit de jbeam en de leesbare naam, klein
-- geschreven). Eerst wat nergens bij hoort, dan wat plaatwerk is ondanks een wielwoord, dan
-- de ophanging en besturing (een deuk daarin zet een wiel uit het lood), dan plaatwerk.
local IGNORE_WORDS = { "steering wheel", "steeringwheel", "steering_wheel", "paddle", "chassis", "subframe" }
local BODY_FIRST_WORDS = { "hubcap", "hub cap", "wheel cover", "wheelcover" }
local WHEEL_WORDS = { "suspension", "strut", "coilover", "shock", "spring", "knuckle", "hub",
  "tierod", "tie_rod", "tie rod", "steering", "controlarm", "control arm", "control_arm",
  "lowerarm", "upperarm", "lower arm", "upper arm", "trailingarm", "trailing arm", "wishbone",
  "swingarm", "4-link", "4link", "_link", " link", "spindle", "axle housing", "axlehousing",
  "axle_housing" }
local BODY_WORDS = { "bumper", "hood", "bonnet", "door", "fender", "panel", "trunk", "tailgate",
  "spoiler", "mirror", "light", "lamp", "glass", "windshield", "window", "grille", "grill",
  "lip", "skirt", "diffuser", "cladding", "roof", "bodykit", "cover", "plate", "bed", "cab",
  "wing", "tongue", "horn", "cape", "visor", "body", "flare", "canopy", "cowl" }

local sequence = 0
local simTime = 0
local level = ""
local housekeepingTimer = 0
local wheelOrder = {}
local errorLogged = false
local senseFailed = false
local senseLogged = false
local halfWidth, halfLength = 0.95, 2.2
local measuredWidth, measuredLength, nativeWheelCount = nil, nil, nil
-- Schade (PCB3). partInfo: per onderdeel (partPath) wat het is en wat het waard is.
local damageTimer = 0
local damageFailed = false
local damageLogged = false
local partInfo = {}
local partValueSum = 0
local lostParts = {}
local dmgDestruction, dmgDamaged, dmgLost, dmgAlign, dmgAxle, dmgLastLost = 0, 0, 0, 0, 0, ""
-- Spelstand (PCB4), zoals pitcrewGame.lua hem in de mailbox zet.
local gameTimer = 0
local gameCounter = ""
local gameAge = 0
local game = {}
-- Schade bij anderen (PCB6), per voertuig-id: zijn laatste schade, wanneer hij ons raakte, hoeveel daarvan van ons is.
local dealtTimer, dealtFailed, dealtLogged = 0, false, false
local otherDamage, otherTouched, otherDealt = {}, {}, {}
local dealtTotal, carsHit, carsWrecked = 0, 0, 0
-- Voertuigen die geen auto zijn: id -> true, eens per seconde uit de mailbox.
local notCars = {}
local notCarsMail = nil
local gameFailed, gameLogged = false, false
-- Pas bij init aanmaken: een fout tijdens het laden zou het hele protocol uitschakelen.
local rayPos, rayDir
-- vec3 hergebruiken scheelt afval bij 60 keer per seconde, maar alleen als :set bestaat.
local canSetVec = false

local function num(value)
  if type(value) == "number" then return value end
  if value == true then return 1 end
  return 0
end

-- Tekst in een vast char-veld: altijd ruimte houden voor de afsluitende nul.
local function text(value, size)
  if type(value) ~= "string" then return "" end
  return value:sub(1, size - 1)
end

local function anyWord(textValue, words)
  for i = 1, #words do
    if string.find(textValue, words[i], 1, true) then return true end
  end
  return false
end

local function endsWith(textValue, suffix)
  return string.sub(textValue, -#suffix) == suffix
end

-- Wat een onderdeel is: "wheel" (ophanging, besturing), "body" (plaatwerk), "root" (de
-- auto zelf) of "other" (motor, interieur ...), en bij "wheel" de as: 1 voor, 2 achter.
local function classifyPart(partPath, displayName)
  local path = type(partPath) == "string" and partPath or ""
  local depth = 0
  for _ in string.gmatch(path, "[^/]+") do depth = depth + 1 end
  if depth <= 1 then return "root", 0 end
  local name = string.lower(string.match(path, "([^/]+)/*$") or path)
  local shown = string.lower(type(displayName) == "string" and displayName or "")
  local key = name .. " " .. shown
  local kind = "other"
  if anyWord(key, IGNORE_WORDS) then
    kind = "other"
  elseif anyWord(key, BODY_FIRST_WORDS) then
    kind = "body"
  elseif anyWord(key, WHEEL_WORDS) then
    kind = "wheel"
  elseif anyWord(key, BODY_WORDS) then
    kind = "body"
  end
  local axle = 0
  if kind == "wheel" then
    local front = string.find(key, "front", 1, true) or string.find(name, "steer", 1, true)
      or endsWith(name, "_f") or endsWith(name, "_fl") or endsWith(name, "_fr")
      or string.find(name, "_f_", 1, true)
    local rear = string.find(key, "rear", 1, true)
      or endsWith(name, "_r") or endsWith(name, "_rl") or endsWith(name, "_rr")
      or string.find(name, "_r_", 1, true)
    if front then axle = axle + 1 end
    if rear then axle = axle + 2 end
  end
  return kind, axle
end

-- Eén keer per voertuig: alle onderdelen met beams, wat ze zijn en wat ze waard zijn. De
-- waarde (uit de jbeam) weegt mee in hoeveel van de auto kapot is, zoals de reparatiekosten
-- in het spel; zonder waarden (veel mods) telt elk onderdeel even zwaar.
local function buildPartInfo()
  partInfo, partValueSum = {}, 0
  local parts = v and v.data and v.data.activeParts
  local data = v and v.data and v.data.activePartsData
  if type(parts) ~= "table" or type(data) ~= "table" then return end
  local count, valued = 0, 0
  for path, partName in pairs(parts) do
    local part = data[partName]
    if type(part) == "table" and type(part.beams) == "table" and next(part.beams) ~= nil then
      local info = part.information
      local kind, axle = classifyPart(path, type(info) == "table" and info.name or nil)
      local value = type(info) == "table" and tonumber(info.value) or 0
      if value == nil or value < 0 then value = 0 end
      partInfo[path] = { kind = kind, axle = axle, value = value }
      count = count + 1
      valued = valued + value
    end
  end
  if valued <= 0 then
    for _, info in pairs(partInfo) do info.value = 1 end
    partValueSum = count
  else
    partValueSum = valued
  end
end

local function resetDamage()
  lostParts = {}
  dmgDestruction, dmgDamaged, dmgLost, dmgAlign, dmgAxle, dmgLastLost = 0, 0, 0, 0, 0, ""
  damageTimer = 0
end

-- Schade per onderdeel optellen (vanuit fill, met een eigen pcall).
local function updateDamage()
  if not (beamstate and beamstate.getPartDamageData) then
    damageFailed = true
    return
  end
  if partValueSum <= 0 then buildPartInfo() end
  local data = beamstate.getPartDamageData()
  if type(data) ~= "table" then return end
  local weighted, damaged, align, front, rear = 0, 0, 0, false, false
  for path, d in pairs(data) do
    local damage = num(d.damage)
    local info = partInfo[path]
    if not info then
      local kind, axle = classifyPart(path, d.name)
      info = { kind = kind, axle = axle, value = 0 }
      partInfo[path] = info
    end
    weighted = weighted + damage * info.value
    if damage >= DAMAGED_LEVEL then damaged = damaged + 1 end
    if info.kind == "wheel" then
      if damage > align then align = damage end
      if damage >= AXLE_LEVEL then
        if info.axle == 1 or info.axle == 3 then front = true end
        if info.axle >= 2 then rear = true end
      end
    elseif info.kind == "body" and damage >= LOST_LEVEL and not lostParts[path] then
      lostParts[path] = true
      dmgLost = dmgLost + 1
      dmgLastLost = type(d.name) == "string" and d.name or ""
    end
  end
  dmgDestruction = partValueSum > 0 and math.min(1, weighted / partValueSum) or 0
  dmgDamaged = damaged
  dmgAlign = align
  dmgAxle = (front and 1 or 0) + (rear and 2 or 0)
end

local function measureDamage(dtSim)
  if damageFailed then return end
  damageTimer = damageTimer - dtSim
  if damageTimer > 0 then return end
  damageTimer = DAMAGE_INTERVAL
  local ok, err = pcall(updateDamage)
  if not ok then
    damageFailed = true
    if not damageLogged then
      damageLogged = true
      log("E", "pitcrew", "PitCrew meet de schade niet meer: " .. tostring(err))
    end
  end
end

local function resetDealt()
  otherDamage, otherTouched, otherDealt = {}, {}, {}
  dealtTotal, carsHit, carsWrecked = 0, 0, 0
  dealtTimer = 0
end

-- Schade die wij bij andere auto's aanrichten (vanuit fill, met een eigen pcall). Een hooibaal of pion (notCars) telt
-- niet: het gaat om auto's.
local function updateDealt()
  if not (mapmgr and mapmgr.getObjects) then
    dealtFailed = true
    return
  end
  local objects = mapmgr.getObjects()
  if not objects then return end
  -- Wie wij raken (mapmgr vult dit voor de game-engine), en hieronder wie ons raakt: van beide kanten gemeld.
  local ours = {}
  local ids = mapmgr.objectCollisionIds
  if type(ids) == "table" then
    for i = 1, #ids do ours[ids[i]] = true end
  end
  local seen = {}
  for id, ov in pairs(objects) do
    local oid = tonumber(ov.id or id)
    if oid and oid ~= objectId and not notCars[oid] then
      seen[oid] = true
      local damage = num(ov.damage)
      local cols = ov.objectCollisions
      if ours[oid] or (type(cols) == "table" and cols[objectId]) then otherTouched[oid] = simTime end
      local before = otherDamage[oid]
      otherDamage[oid] = damage
      if before and damage < before then
        otherDealt[oid] = nil -- gerepareerd of opnieuw neergezet: telt weer als nieuw
      elseif before and damage > before then
        local touched = otherTouched[oid]
        if touched and simTime - touched <= DEALT_AFTER then
          local rise = damage - before
          local had = otherDealt[oid] or 0
          local now = had + rise
          otherDealt[oid] = now
          dealtTotal = dealtTotal + rise
          if had < HIT_DAMAGE and now >= HIT_DAMAGE then carsHit = carsHit + 1 end
          if had < WRECK_DAMAGE and now >= WRECK_DAMAGE then carsWrecked = carsWrecked + 1 end
        end
      end
    end
  end
  -- Weg (verwijderd, of terug in de pool van het verkeer): vergeten; een id dat terugkomt begint opnieuw.
  for oid in pairs(otherDamage) do
    if not seen[oid] then otherDamage[oid], otherTouched[oid], otherDealt[oid] = nil, nil, nil end
  end
end

local function measureDealt(dtSim)
  if dealtFailed then return end
  dealtTimer = dealtTimer - dtSim
  if dealtTimer > 0 then return end
  dealtTimer = DEALT_INTERVAL
  local ok, err = pcall(updateDealt)
  if not ok then
    dealtFailed = true
    if not dealtLogged then
      dealtLogged = true
      log("E", "pitcrew", "PitCrew meet de schade bij anderen niet meer: " .. tostring(err))
    end
  end
end

-- Het level is alleen bekend in de game-engine, niet in het voertuig. Vraag het daar
-- op; het antwoord komt terug via een mailbox.
local function requestLevel()
  obj:queueGameEngineLua("be:sendToMailbox('" .. LEVEL_MAILBOX .. "', getCurrentLevelIdentifier() or '')")
end

-- Wielen op naam in de volgorde van PitCrew: linksvoor, rechtsvoor, linksachter, rechtsachter.
local function clearGame()
  game = { missionId = "", missionType = "", missionName = "", flags = 0, stageTime = 0,
    stageDistance = 0, stageLength = 0, serial = 0, recoveries = 0, checkpoints = 0,
    raceTime = 0, lapTime = 0, lastLapTime = 0, laps = 0, lapCount = 0, raceFlags = 0,
    pacenote = "", pacenoteSerial = 0, contextKnown = false,
    nativeOnRoad = -1, nativeInvalidLap = -1, nativePlacement = -1, nativeSegment = -1,
    replayFlags = 0, replayPosition = -1, replaySpeed = -1, replaySerial = 0, replayFocus = 0 }
end

-- De id's van rekwisieten en aanhangers (komma's), alleen opnieuw lezen als het bericht veranderde.
local function readNotCars()
  local mail = obj:getLastMailbox(PROPS_MAILBOX)
  if type(mail) ~= "string" then mail = "" end
  if mail == notCarsMail then return end
  notCarsMail = mail
  notCars = {}
  for id in string.gmatch(mail, "[^,]+") do
    local n = tonumber(id)
    if n then notCars[n] = true end
  end
end

-- De spelstand uit de mailbox (velden gescheiden door "|", zie pitcrewGame.lua).
local function readGame(dtSim)
  gameAge = gameAge + dtSim
  local mail = obj:getLastMailbox(GAME_MAILBOX)
  if type(mail) == "string" and mail ~= "" then
    local f = {}
    for part in string.gmatch(mail .. "|", "([^|]*)|") do f[#f + 1] = part end
    if (f[1] == "2" and #f >= 20) or (f[1] == "3" and #f >= 24) or (f[1] == "4" and #f >= 29) then
      if f[2] ~= gameCounter then
        gameCounter = f[2]
        gameAge = 0
      end
      if gameAge <= GAME_STALE then
        game.missionId, game.missionType, game.missionName = f[3], f[4], f[5]
        game.flags = tonumber(f[6]) or 0
        game.stageTime = tonumber(f[7]) or 0
        game.stageDistance = tonumber(f[8]) or 0
        game.stageLength = tonumber(f[9]) or 0
        game.serial = tonumber(f[10]) or 0
        game.recoveries = tonumber(f[11]) or 0
        game.checkpoints = tonumber(f[12]) or 0
        game.raceTime = tonumber(f[13]) or 0
        game.lapTime = tonumber(f[14]) or 0
        game.lastLapTime = tonumber(f[15]) or 0
        game.laps = tonumber(f[16]) or 0
        game.lapCount = tonumber(f[17]) or 0
        game.raceFlags = tonumber(f[18]) or 0
        game.pacenote = f[19]
        game.pacenoteSerial = tonumber(f[20]) or 0
        game.contextKnown = true
        local observations = f[1] == "3" or f[1] == "4"
        game.nativeOnRoad = observations and tonumber(f[21]) or -1
        game.nativeInvalidLap = observations and tonumber(f[22]) or -1
        game.nativePlacement = observations and tonumber(f[23]) or -1
        game.nativeSegment = observations and tonumber(f[24]) or -1
        game.replayFlags = f[1] == "4" and tonumber(f[25]) or 0
        game.replayPosition = f[1] == "4" and tonumber(f[26]) or -1
        game.replaySpeed = f[1] == "4" and tonumber(f[27]) or -1
        game.replaySerial = f[1] == "4" and tonumber(f[28]) or 0
        game.replayFocus = f[1] == "4" and tonumber(f[29]) or 0
        return
      end
    end
  end
  clearGame()
end

local function updateGame(dtSim)
  if gameFailed then return end
  gameTimer = gameTimer - dtSim
  -- The protocol is sent on wall time even when simulation time is paused. Replay pause/seek changes must still be
  -- read from the GE mailbox on those frames instead of waiting for a simulation timer that cannot advance.
  if gameTimer > 0 and dtSim > 0 then return end
  local elapsed = GAME_INTERVAL - gameTimer
  gameTimer = GAME_INTERVAL
  local ok, err = pcall(readGame, elapsed)
  if not ok then
    gameFailed = true
    clearGame()
    if not gameLogged then
      gameLogged = true
      log("E", "pitcrew", "PitCrew leest de spelstand niet meer: " .. tostring(err))
    end
  end
end

local function mapWheels()
  wheelOrder = {}
  nativeWheelCount = nil
  if not wheels or not wheels.wheelRotators then return end
  local byName = {}
  nativeWheelCount = 0
  for _, wd in pairs(wheels.wheelRotators) do
    nativeWheelCount = nativeWheelCount + 1
    if type(wd.name) == "string" then byName[string.upper(wd.name)] = wd end
  end
  wheelOrder[1] = byName["FL"]
  wheelOrder[2] = byName["FR"]
  wheelOrder[3] = byName["RL"]
  wheelOrder[4] = byName["RR"]
end

-- Afstand van het midden tot de carrosserie in een richting, voor een auto als
-- rechthoek. Daarmee wordt een gemeten straal echte speling: wat er naast de auto past.
local function bodyRadius(angleRad)
  local c, s = math.abs(math.cos(angleRad)), math.abs(math.sin(angleRad))
  local rc = c > 1e-4 and halfLength / c or math.huge
  local rs = s > 1e-4 and halfWidth / s or math.huge
  return math.min(rc, rs)
end

local function vecAt(v, x, y, z)
  if canSetVec then
    v:set(x, y, z)
    return v
  end
  return vec3(x, y, z)
end

-- Afmetingen van dit voertuig; bij twijfel de maten van een gemiddelde auto. Via pcall
-- aangeroepen: dit draait buiten fill(), dus een fout hier zou het protocol slopen.
local function measureBody()
  measuredWidth, measuredLength = nil, nil
  local w = obj.getInitialWidth and obj:getInitialWidth() or 0
  local l = obj.getInitialLength and obj:getInitialLength() or 0
  if type(w) == "number" and w == w and w < math.huge and w > 0.5 then measuredWidth = w end
  if type(l) == "number" and l == l and l < math.huge and l > 1.0 then measuredLength = l end
  halfWidth = (measuredWidth or 1.9) * 0.5
  halfLength = (measuredLength or 4.4) * 0.5
end

-- Eén keer uitzoeken of vec3 hergebruikt mag worden; zo niet, dan maken we ze per keer.
local function probeVec()
  canSetVec = false
  if not pcall(function() rayPos, rayDir = vec3(0, 0, 0), vec3(0, 0, 0) end) then
    senseFailed = true -- zonder vec3 kunnen we geen straal uitzetten
    return
  end
  local v = vec3(0, 0, 0)
  canSetVec = pcall(function() v:set(1, 2, 3) end) and v.x == 1
end

-- Ruimte rond de auto: per hoek een korte straal naar de vaste wereld.
--
-- De straal begint een halve meter boven obj:getPosition() en gaat horizontaal. In de
-- game gemeten (MCP, motorsports_playground): getPosition() ligt maar 0,13 m boven de
-- grond, dus de straal zit op ~0,63 m - kniehoogte. Dat is bewust laag: de betonblokken
-- daar zijn nog geen 1,1 m hoog, en op halve autohoogte ging elke straal er overheen.
-- Horizontaal blijft vlakke grond buiten beeld; de normalen van de treffers stonden
-- rechtop, dus dit raakt echt muren en geen talud.
local function senseWalls(o, px, py, pz, fx, fy)
  local rx, ry = fy, -fx -- rechts van de auto, plat gerekend (Z is omhoog in BeamNG)
  local nearest, nearestAngle = math.huge, 0
  for i = 1, #SENSE_ANGLES do
    local deg = SENSE_ANGLES[i]
    local rad = deg * math.pi / 180
    local c, s = math.cos(rad), math.sin(rad)
    local radius = bodyRadius(rad)
    local maxDist = radius + SENSE_RANGE
    local hit = obj:castRayStatic(vecAt(rayPos, px, py, pz + 0.5),
                                  vecAt(rayDir, fx * c + rx * s, fy * c + ry * s, 0), maxDist)
    if hit < maxDist - 0.01 then
      local clear = math.max(0, hit - radius)
      if clear < nearest then nearest, nearestAngle = clear, deg end
      if deg == 90 then o.wallRight = clear elseif deg == -90 then o.wallLeft = clear end
    end
  end
  if nearest < math.huge then
    o.wallNearest, o.wallBearing = nearest, nearestAngle
  end
end

-- Het dichtstbijzijnde andere voertuig. De game-engine houdt van elk voertuig de positie
-- bij en stuurt die naar de voertuigen toe; mapmgr levert dat hier af.
local function senseVehicles(o, px, py, pz, fx, fy, vx, vy, vz)
  if not (mapmgr and mapmgr.getObjects) then return end
  local objects = mapmgr.getObjects()
  if not objects then return end

  local best, bestDist, count = nil, math.huge, 0
  for id, ov in pairs(objects) do
    local oid = tonumber(ov.id or id)
    -- Een hooibaal of pion langs de weg is geen tandempartner.
    if oid and oid ~= objectId and ov.pos and not notCars[oid] then
      count = count + 1
      local dx, dy, dz = ov.pos.x - px, ov.pos.y - py, ov.pos.z - pz
      local d = math.sqrt(dx * dx + dy * dy + dz * dz)
      if d < bestDist then best, bestDist = ov, d end
    end
  end
  o.otherCount = count
  if not best or bestDist > OTHER_RANGE then return end

  local rx, ry = fy, -fx
  local dx, dy, dz = best.pos.x - px, best.pos.y - py, best.pos.z - pz
  local bearing = math.atan2(dx * rx + dy * ry, dx * fx + dy * fy)

  -- Zijn rijrichting, plat gerekend. Zonder richting nemen we de onze aan.
  local ofx, ofy = fx, fy
  if best.dirVec then
    local flen = math.sqrt(best.dirVec.x * best.dirVec.x + best.dirVec.y * best.dirVec.y)
    if flen > 0.01 then ofx, ofy = best.dirVec.x / flen, best.dirVec.y / flen end
  end

  -- Ruimte tussen de carrosserieen: hart-op-hart min beide carrosserieen in die richting.
  -- Zijn maten kennen we niet, dus we rekenen met de onze - dicht genoeg voor punten.
  local backBearing = math.atan2(-dx * ofy + dy * ofx, -dx * ofx - dy * ofy)
  o.otherGap = math.max(0, bestDist - bodyRadius(bearing) - bodyRadius(backBearing))
  o.otherBearing = math.deg(bearing)
  o.otherHeading = math.deg(math.atan2(ofx * rx + ofy * ry, ofx * fx + ofy * fy))

  local ovx, ovy, ovz = 0, 0, 0
  if best.vel then ovx, ovy, ovz = best.vel.x, best.vel.y, best.vel.z end
  o.otherSpeed = math.sqrt(ovx * ovx + ovy * ovy + ovz * ovz)
  if bestDist > 0.01 then
    o.otherClosing = ((vx - ovx) * dx + (vy - ovy) * dy + (vz - ovz) * dz) / bestDist
  end
  -- Zijn drifthoek, zelfde afspraak als de onze: + is met de neus naar links weggegleden.
  if o.otherSpeed > 1 then
    o.otherSlip = math.deg(math.atan2(ovx * ofy - ovy * ofx, ovx * ofx + ovy * ofy))
  end
end

-- Alles wat gemeten wordt in een eigen pcall: gaat het mis, dan blijft de telemetrie
-- lopen en gaat het meten uit in plaats van elk frame opnieuw te struikelen.
local function sense(o, px, py, pz, fwd, vx, vy, vz)
  local speed = math.sqrt(vx * vx + vy * vy + vz * vz)
  if senseFailed or speed < SENSE_MIN_SPEED then return end

  local flen = math.sqrt(fwd.x * fwd.x + fwd.y * fwd.y)
  if flen < 0.01 then return end -- recht omhoog of omlaag: plat meten heeft geen zin
  local fx, fy = fwd.x / flen, fwd.y / flen

  local ok, err = pcall(senseWalls, o, px, py, pz, fx, fy)
  if ok then ok, err = pcall(senseVehicles, o, px, py, pz, fx, fy, vx, vy, vz) end
  if not ok then
    senseFailed = true
    if not senseLogged then
      senseLogged = true
      log("E", "pitcrew", "PitCrew meet de omgeving niet meer: " .. tostring(err))
    end
  end
end

local function init()
  sequence = 0
  simTime = 0
  level = ""
  housekeepingTimer = 0
  errorLogged = false
  senseFailed = false
  damageFailed = false
  dealtFailed = false
  gameFailed = false
  gameTimer, gameCounter, gameAge = 0, "", 0
  notCars, notCarsMail = {}, nil
  clearGame()
  probeVec()
  pcall(measureBody)
  mapWheels()
  requestLevel()
  resetDamage()
  resetDealt()
  partValueSum = 0 -- de onderdelen worden bij de eerste meting opgezocht
end

local function reset()
  simTime = 0
  pcall(measureBody)
  mapWheels()
  requestLevel()
  resetDamage() -- gerepareerd: alles wat eraf lag zit er weer aan
  -- De schade bij anderen blijft gedaan; alleen de contacttijden gaan mee met de klok, die weer bij 0 begint.
  otherTouched = {}
end

local function getAddress() return ADDRESS end
local function getPort() return PORT end
local function getMaxUpdateRate() return UPDATE_RATE end

-- Grafische stap: goedkoop, en 60 Hz is ruim genoeg voor coaching en drift.
local function isPhysicsStepUsed() return false end

local function getStructDefinition()
  return [[
    char     magic[4];                  // "PCB8"; PCB1-7 prefixes remain unchanged
    unsigned sequence;                  // telt op per verstuurd pakket
    float    simTime;                   // seconden sinds laden/resetten van het voertuig
    unsigned vehicleId;                 // objectId van het voertuig
    char     vehicle[48];               // voertuignaam uit de jbeam-informatie
    char     model[32];                 // map van het voertuig, bv. "sunburst"
    char     level[48];                 // level, bv. "west_coast_usa"
    float    posX, posY, posZ;          // wereldpositie (m), Z omhoog
    float    velX, velY, velZ;          // wereldsnelheid (m/s)
    float    fwdX, fwdY, fwdZ;          // rijrichting (eenheidsvector)
    float    upX, upY, upZ;             // "omhoog" van de auto (eenheidsvector)
    float    rpm, maxRpm;
    int      gear;                      // -1 achteruit, 0 neutraal, 1+ vooruit
    float    throttle, brake, clutch;   // 0..1
    float    handbrake;                 // 0..1
    float    steering;                  // -1 links .. 1 rechts
    float    fuelRatio, fuelVolume, fuelCapacity; // 0..1, liters, liters
    float    wheelspeed, airspeed;      // m/s
    float    waterTemp, oilTemp;        // graden Celsius
    float    wheelAngularVelocity[4];   // rad/s, FL FR RL RR
    float    wheelRadius[4];            // m
    float    brakeTemp[4];              // graden Celsius (oppervlak)
    unsigned flags;                     // 1 ABS actief, 2 TCS/ESC actief, 4 motor draait
    float    damage;                    // schade (opgenomen energie, J)
    float    wallLeft, wallRight;       // speling naast de auto (m), -1 = niets in de buurt
    float    wallNearest;               // kleinste speling rondom (m), -1 = niets in de buurt
    float    wallBearing;               // waar die zit t.o.v. de neus (graden, + is rechts)
    unsigned otherCount;                // andere voertuigen in de wereld
    float    otherGap;                  // ruimte tot het dichtstbijzijnde (m), -1 = geen
    float    otherBearing;              // waar het staat (graden, + is rechts)
    float    otherHeading;              // verschil in rijrichting (graden)
    float    otherClosing;              // naderingssnelheid (m/s, + is dichterbij komen)
    float    otherSpeed;                // zijn snelheid (m/s)
    float    otherSlip;                 // zijn drifthoek (graden)
    float    vehicleWidth, vehicleLength; // maten van onze auto (m)
    float    wheelLoad[4];              // kracht op de grond per wiel (N), FL FR RL RR; 0 in de lucht
    unsigned wheelState;                // bits 0-3 op de grond, 4-7 wiel eraf, 8-11 band lek, 15 alle vier gevonden
    float    destruction;               // 0..1: hoeveel van de auto kapot is (naar de waarde van de onderdelen)
    unsigned partsDamaged;              // onderdelen met zichtbare schade (vanaf 25%)
    unsigned partsLost;                 // plaatwerkdelen kapot of eraf, geteld sinds laden of resetten
    float    alignmentDamage;           // 0..1: zwaarste schade aan ophanging of besturing
    unsigned alignmentAxle;             // welke as: 1 voor, 2 achter, 3 beide
    char     lastLostPart[32];          // naam van het laatst verloren plaatwerkdeel
    char     missionId[64];             // lopende missie, bv. "east_coast_usa/rallyStage/001-backroads"
    char     missionType[24];           // bv. "rallyStage", "rallyLoop", "timeTrial"
    char     missionName[48];           // naam zoals het spel hem toont
    unsigned gameFlags;                 // 1 missie, 2 missie start/stopt, 4 rallyproef, 8 klok loopt, 16 uitgereden, 32 scenario
    float    stageTime;                 // officiele proeftijd (s)
    float    stageDistance;             // afgelegd op de proef (m)
    float    stageLength;               // lengte van de proef (m)
    unsigned stageSerial;               // telt op bij elke (her)start van een proef
    unsigned recoveries;                // keren teruggezet op de weg deze proef
    unsigned checkpoints;               // controlepunten gepasseerd deze proef
    float    raceTime;                  // racetijd van het spel (s)
    float    lapTime;                   // tijd in de lopende ronde (s)
    float    lastLapTime;               // vorige ronde (s), 0 = nog geen
    unsigned lapsCompleted;             // ronden klaar
    unsigned lapCount;                  // ronden in de race
    unsigned raceFlags;                 // 1 race bekend, 2 rondcircuit, 4 uitgereden, 8 loopt
    char     pacenote[64];              // laatste notitie van de navigator (rallyproef)
    unsigned pacenoteSerial;            // telt op bij elke nieuwe notitie
    float    damageDealt;               // schade die wij bij andere auto's aanrichtten, opgeteld (eenheid van damage)
    unsigned carsHit;                   // auto's met minstens 500 schade van ons
    unsigned carsWrecked;               // auto's met minstens 10000 schade van ons (total loss)
    unsigned observationFlags;          // 1 measured width, 2 measured length, 4 fresh game mailbox, 8 wheel count known
    unsigned wheelObservationFlags[4];  // 1 mapped; 2 materials; 4 dynamic radius; 8 width; 16 depth; 32 slip; 64 sideslip; 128 energy; 256 peak; 512 load; 1024 nominal radius
    int      contactMaterial1Raw[4], contactMaterial2Raw[4]; // raw native pair; -1 unknown
    float    dynamicRadiusM[4], tyreWidthM[4], contactDepthM[4];
    float    longitudinalSlipRaw[4], lateralSlipRaw[4], slipEnergyRaw[4];
    float    peakForceRaw[4], nativeWheelLoadN[4];
    int      nativeOnRoad, nativeInvalidLap, nativePlacement, nativeSegment; // -1 unavailable; race diagnostics, not universal legality
    float    gameObservationAgeS;       // vehicle simulation seconds; freezes with that clock
    unsigned nativeWheelCount;
    float    measuredBodyWidthM, measuredBodyLengthM; // valid only with observationFlags; no fallback measurement
    unsigned replayFlags;              // PCB8: 1 native mode known, 2 playback, 4 paused, 8 clock known, 16 speed known, 32 focus known
    float    replayPositionSeconds, replaySpeed; // clip image time, never absolute race time
    unsigned replaySerial, replayFocusVehicleId; // serial hides native replay filename/path
  ]]
end

local function fill(o, dtSim)
  local ev = electrics.values
  if not ev or ev.rpm == nil then return false end -- voertuig nog niet klaar

  simTime = simTime + dtSim
  housekeepingTimer = housekeepingTimer - dtSim
  if housekeepingTimer <= 0 then
    housekeepingTimer = 1
    local mailbox = obj:getLastMailbox(LEVEL_MAILBOX)
    if type(mailbox) == "string" and mailbox ~= "" then
      level = mailbox
    else
      requestLevel()
    end
    if not wheelOrder[1] then mapWheels() end
    pcall(readNotCars)
  end

  o.sequence = sequence + 1
  o.simTime = simTime
  o.vehicleId = objectId or 0
  local info = v and v.data and v.data.information
  o.vehicle = text(info and info.name, 48)
  o.model = text(type(vehiclePath) == "string" and vehiclePath:match("vehicles/([^/]+)") or "", 32)
  o.level = text(level, 48)

  o.posX, o.posY, o.posZ = obj:getPositionXYZ()
  o.velX, o.velY, o.velZ = obj:getVelocityXYZ()
  local fwd = obj:getDirectionVector()
  o.fwdX, o.fwdY, o.fwdZ = fwd.x, fwd.y, fwd.z
  local up = obj:getDirectionVectorUp()
  o.upX, o.upY, o.upZ = up.x, up.y, up.z

  o.rpm = num(ev.rpm)
  o.maxRpm = num(ev.maxrpm)
  o.gear = num(ev.gearIndex)
  o.throttle = num(ev.throttle)
  o.brake = num(ev.brake)
  o.clutch = num(ev.clutch)
  o.handbrake = num(ev.parkingbrake)
  o.steering = num(ev.steering_input)
  o.fuelRatio = num(ev.fuel)
  o.fuelVolume = num(ev.fuelVolume)
  o.fuelCapacity = num(ev.fuelCapacity)
  o.wheelspeed = num(ev.wheelspeed)
  o.airspeed = num(ev.airspeed)
  o.waterTemp = num(ev.watertemp)
  o.oilTemp = num(ev.oiltemp)

  local contact, broken, flat, mapped = 0, 0, 0, 0
  for i = 1, 4 do
    local wd = wheelOrder[i]
    local slot = i - 1
    local observation = 0
    o.contactMaterial1Raw[slot], o.contactMaterial2Raw[slot] = -1, -1
    -- Fresh availability per packet: unmapped wheels cannot retain an earlier sample.
    local function optional(value, mask, array, positive)
      local known = type(value) == "number" and value == value and value > -math.huge and value < math.huge
        and (not positive or value > 0)
      array[slot] = known and value or 0
      if known then observation = observation + mask end
    end
    optional(wd and wd.dynamicRadius, 4, o.dynamicRadiusM, true)
    optional(wd and wd.tireWidth, 8, o.tyreWidthM, true)
    optional(wd and wd.contactDepth, 16, o.contactDepthM)
    optional(wd and wd.lastSlip, 32, o.longitudinalSlipRaw)
    optional(wd and wd.lastSideSlip, 64, o.lateralSlipRaw)
    optional(wd and wd.slipEnergy, 128, o.slipEnergyRaw)
    optional(wd and wd.peakForce, 256, o.peakForceRaw)
    optional(wd and wd.downForceRaw, 512, o.nativeWheelLoadN)
    if wd then
      observation = observation + 1
      local m1, m2 = wd.contactMaterialID1, wd.contactMaterialID2
      if type(m1) == "number" and type(m2) == "number" and m1 >= -1 and m2 >= -1
          and m1 <= 2147483647 and m2 <= 2147483647 and m1 == math.floor(m1) and m2 == math.floor(m2) then
        o.contactMaterial1Raw[slot], o.contactMaterial2Raw[slot] = m1, m2
        observation = observation + 2
      end
      if type(wd.radius) == "number" and wd.radius > 0 and wd.radius < math.huge then observation = observation + 1024 end
      o.wheelAngularVelocity[i - 1] = num(wd.angularVelocity)
      o.wheelRadius[i - 1] = num(wd.radius)
      o.brakeTemp[i - 1] = num(wd.brakeSurfaceTemperature)
      local load = num(wd.downForceRaw)
      o.wheelLoad[i - 1] = load
      local bitValue = 2 ^ (i - 1)
      mapped = mapped + 1
      if load > CONTACT_FORCE then contact = contact + bitValue end
      if wd.isBroken then broken = broken + bitValue end
      if wd.isTireDeflated then flat = flat + bitValue end
    end
    o.wheelObservationFlags[slot] = observation
  end
  o.wheelState = contact + broken * 16 + flat * 256 + (mapped == 4 and 32768 or 0)

  local flags = 0
  if num(ev.absActive) ~= 0 then flags = flags + 1 end
  if num(ev.tcsActive) ~= 0 or num(ev.escActive) ~= 0 then flags = flags + 2 end
  if num(ev.engineRunning) ~= 0 then flags = flags + 4 end
  o.flags = flags
  o.damage = beamstate and num(beamstate.damage) or 0

  -- Niets gemeten is -1, niet 0: nul zou "raakt de muur" betekenen.
  o.wallLeft, o.wallRight, o.wallNearest, o.wallBearing = -1, -1, -1, 0
  o.otherCount, o.otherGap, o.otherBearing, o.otherHeading = 0, -1, 0, 0
  o.otherClosing, o.otherSpeed, o.otherSlip = 0, 0, 0
  o.vehicleWidth, o.vehicleLength = halfWidth * 2, halfLength * 2
  sense(o, o.posX, o.posY, o.posZ, fwd, o.velX, o.velY, o.velZ)

  measureDamage(dtSim)
  o.destruction = dmgDestruction
  o.partsDamaged = dmgDamaged
  o.partsLost = dmgLost
  o.alignmentDamage = dmgAlign
  o.alignmentAxle = dmgAxle
  o.lastLostPart = text(dmgLastLost, 32)

  measureDealt(dtSim)
  o.damageDealt = dealtTotal
  o.carsHit = carsHit
  o.carsWrecked = carsWrecked

  updateGame(dtSim)
  o.missionId = text(game.missionId, 64)
  o.missionType = text(game.missionType, 24)
  o.missionName = text(game.missionName, 48)
  o.gameFlags = game.flags or 0
  o.stageTime = game.stageTime or 0
  o.stageDistance = game.stageDistance or 0
  o.stageLength = game.stageLength or 0
  o.stageSerial = game.serial or 0
  o.recoveries = game.recoveries or 0
  o.checkpoints = game.checkpoints or 0
  o.raceTime = game.raceTime or 0
  o.lapTime = game.lapTime or 0
  o.lastLapTime = game.lastLapTime or 0
  o.lapsCompleted = game.laps or 0
  o.lapCount = game.lapCount or 0
  o.raceFlags = game.raceFlags or 0
  o.pacenote = text(game.pacenote, 64)
  o.pacenoteSerial = game.pacenoteSerial or 0

  o.observationFlags = (measuredWidth and 1 or 0) + (measuredLength and 2 or 0)
    + (game.contextKnown and 4 or 0) + (nativeWheelCount and 8 or 0)
  o.measuredBodyWidthM, o.measuredBodyLengthM = measuredWidth or 0, measuredLength or 0
  o.nativeWheelCount = nativeWheelCount or 0
  o.nativeOnRoad, o.nativeInvalidLap = game.nativeOnRoad or -1, game.nativeInvalidLap or -1
  o.nativePlacement, o.nativeSegment = game.nativePlacement or -1, game.nativeSegment or -1
  o.gameObservationAgeS = gameAge
  o.replayFlags = game.replayFlags or 0
  o.replayPositionSeconds, o.replaySpeed = game.replayPosition or -1, game.replaySpeed or -1
  o.replaySerial, o.replayFocusVehicleId = game.replaySerial or 0, game.replayFocus or 0

  sequence = sequence + 1
  o.magic = "PCB8" -- als laatste: pas nu is het pakket compleet
  return true
end

local function fillStruct(o, dtSim)
  local ok, err = pcall(fill, o, dtSim)
  if not ok then
    o.magic = "\0\0\0\0"
    if not errorLogged then
      errorLogged = true
      log("E", "pitcrew", "PitCrew-protocol overgeslagen: " .. tostring(err))
    end
  end
end

M.init = init
M.reset = reset
M.getAddress = getAddress
M.getPort = getPort
M.getMaxUpdateRate = getMaxUpdateRate
M.getStructDefinition = getStructDefinition
M.fillStruct = fillStruct
M.isPhysicsStepUsed = isPhysicsStepUsed

return M
