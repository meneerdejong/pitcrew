-- PitCrew-koppeling voor Assetto Corsa (CSP Lua-app)
--
-- Vult het gedeelde geheugen aan met ruimte rond de auto en afzonderlijk gelabelde
-- CSP-wiel-/oppervlakobservaties. De basisgegevens (snelheid, gas, rondetijden)
-- blijven uit het gedeelde geheugen komen. Een gemeten oppervlak is geen afgeleide
-- legale baanrand; het bericht bewaart onbekende waarden als onbekend.
--
-- Verbinding: een WebSocket naar 127.0.0.1:4581, dus alleen naar deze computer.
-- CSP-apps kunnen geen UDP openen - vandaar een WebSocket in plaats van het
-- UDP-pakket dat de BeamNG-koppeling gebruikt. Het bericht is één regel JSON, zodat
-- je in een log kunt zien wat er langskomt.
--
-- Dit script leest alleen: het verandert niets aan de auto, de sessie of het spel.
-- Een fout mag het rijden nooit verstoren, dus het meten zit in een pcall en gaat na
-- een fout definitief uit.
--
-- Velden (zelfde betekenis als "PCB2" van BeamNG, zie Docs/DRIFT-SCORING.md):
--   m  label "PCA1"          s   volgnummer
--   wl ruimte links (m)      wr  ruimte rechts (m)     -1 = niets in de buurt
--   wn kleinste ruimte (m)   wb  richting daarvan (graden, + = rechts)
--   oc andere auto's         og  ruimte tot de dichtstbijzijnde (m), -1 = geen
--   ob richting (graden)     oh  verschil in rijrichting (graden)
--   ocl naderingssnelheid (m/s)   os zijn snelheid (m/s)   osl zijn drifthoek (graden)
--   vw breedte auto (m)      vl  lengte auto (m)
--   tl optionele PCA1-TL1-observaties van gebruikerauto 0 (geen baangrenspolygoon)
--   rf optionele PCA1-RF1: benoemd replayveld, los van live physics en tracklimits
--   lf optionele PCA1-LF1: het veld tijdens het rijden (plek, snelheid, naam, stand per auto), voor de spotter

local PORT = 4581
local SEND_HZ = 30
local SENSE_RANGE = 6
local SENSE_MIN_SPEED_KMH = 10
-- Verder dan dit is een andere auto geen tandem meer.
local OTHER_RANGE = 60
-- Staat de normaal van de treffer meer rechtop dan dit, dan is het grond en geen muur.
-- BeamNG kan dat niet zien; CSP geeft de normaal wel terug, dus hier filteren we echt.
local GROUND_NORMAL_Y = 0.7
-- Hoeken waaronder we rondkijken (graden vanaf de neus, + is de kant van car.side).
local SENSE_ANGLES = { 0, 45, 90, 135, 180, -135, -90, -45 }

local socket = nil
-- Pas waar zodra PitCrew teruggroet: web.socket() geeft meteen een object terug, ook
-- als er niemand luistert.
local connected = false
local sequence = 0
local sendTimer = 0
local senseFailed = false
-- Het veld tijdens het rijden gaat om het andere bericht mee; na een fout nooit meer.
local LIVE_FIELD_EVERY = 2
local liveFailed = false
local lastError = nil
local sent = 0
local hitPoint, hitNormal = vec3(), vec3()

-- Hetzelfde gelezen CSP-contract als de beproefde Track Probe. Onbekend blijft
-- afwezig; vooral false (ongeldig oppervlak) mag nooit via "or nil" verdwijnen.
local function read(object, key)
  if object == nil then return nil end
  local ok, value = pcall(function() return object[key] end)
  if not ok then return nil end
  return value
end

local function call(fn, ...)
  if type(fn) ~= 'function' then return nil end
  local ok, value = pcall(fn, ...)
  if not ok then return nil end
  return value
end

local function jsonString(value)
  if type(value) ~= 'string' then return nil end
  return '"' .. value:gsub('[%z\1-\31\\"]', function(c)
    if c == '"' then return '\\"' end
    if c == '\\' then return '\\\\' end
    return string.format('\\u%04x', string.byte(c))
  end) .. '"'
end

local function jsonNumber(value)
  if type(value) ~= 'number' or value ~= value or value == math.huge or value == -math.huge then return nil end
  return string.format('%.12g', value)
end

local function jsonBool(value)
  if type(value) ~= 'boolean' then return nil end
  return value and 'true' or 'false'
end

local function jsonVector(value)
  local x, y, z = jsonNumber(read(value, 'x')), jsonNumber(read(value, 'y')), jsonNumber(read(value, 'z'))
  if not x or not y or not z then return nil end
  return '[' .. x .. ',' .. y .. ',' .. z .. ']'
end

local function field(parts, key, encoded)
  if encoded ~= nil then parts[#parts + 1] = '"' .. key .. '":' .. encoded end
end

-- Eén regel per auto die meedoet, voor het replayveld en het veld tijdens het rijden. live: ook de snelheid als
-- vector (waarmee PitCrew een auto tussen twee berichten door laat bewegen) en zijn rondetijden.
local function fieldCars(sim, live)
  local cars, count = {}, read(sim, 'carsCount')
  if type(count) ~= 'number' or count < 0 or count > 128 or count ~= math.floor(count) then return nil end
  for i = 0, count - 1 do
    local car = ac.getCar(i)
    if car and read(car, 'isActive') == true and read(car, 'isConnected') ~= false then
      local row = { '"active":true' }
      field(row, 'i', jsonNumber(i))
      field(row, 'id', jsonString(call(ac.getCarID, i)))
      field(row, 'name', jsonString(call(ac.getDriverName, i)))
      field(row, 'connected', jsonBool(read(car, 'isConnected')))
      field(row, 'rank', jsonNumber(read(car, 'racePosition')))
      field(row, 'laps', jsonNumber(read(car, 'sessionLapCount')))
      field(row, 'spline', jsonNumber(read(car, 'splinePosition')))
      field(row, 'speedKmh', jsonNumber(read(car, 'speedKmh')))
      field(row, 'world', jsonVector(read(car, 'position')))
      if live then
        field(row, 'vel', jsonVector(read(car, 'velocity')))
        field(row, 'best', jsonNumber(read(car, 'bestLapTimeMs')))
        field(row, 'last', jsonNumber(read(car, 'previousLapTimeMs')))
      end
      local pit, lane = read(car, 'isInPit'), read(car, 'isInPitlane')
      local inPit = nil
      if pit == true or lane == true then inPit = true
      elseif pit == false and lane == false then inPit = false end
      field(row, 'pit', jsonBool(inPit))
      cars[#cars + 1] = '{' .. table.concat(row, ',') .. '}'
    end
  end
  return cars
end

-- CSP's own StateCar index/name/rank/progress contract. These are scoring observations, not camera-car physics.
-- Missing fields stay absent; neither a class, a retirement nor an individual finish is reconstructed here.
local function replayField()
  local sim = ac.getSim()
  if not sim or read(sim, 'isReplayActive') ~= true then return 'null' end
  local parts = { '"v":1', '"replay":true' }
  field(parts, 'paused', jsonBool(read(sim, 'isPaused')))
  field(parts, 'started', jsonBool(read(sim, 'isSessionStarted')))
  field(parts, 'track', jsonString(call(ac.getTrackID)))
  field(parts, 'layout', jsonString(call(ac.getTrackLayout)))
  field(parts, 'trackLength', jsonNumber(read(sim, 'trackLengthM')))
  field(parts, 'sessionIndex', jsonNumber(read(sim, 'currentSessionIndex')))
  field(parts, 'focus', jsonNumber(read(sim, 'focusedCar')))
  local kind, session = read(sim, 'raceSessionType'), 'unknown'
  local types = read(ac, 'SessionType')
  if types and kind ~= nil then
    if kind == read(types, 'Race') then session = 'race'
    elseif kind == read(types, 'Qualify') then session = 'qualify'
    elseif kind == read(types, 'Practice') then session = 'practice'
    elseif kind == read(types, 'Hotlap') or kind == read(types, 'TimeAttack') then session = 'timeattack' end
  end
  field(parts, 'session', jsonString(session))
  local cars = fieldCars(sim, false)
  if not cars then return 'null' end
  field(parts, 'cars', '[' .. table.concat(cars, ',') .. ']')
  return '{' .. table.concat(parts, ',') .. '}'
end

-- Het veld terwijl je zelf rijdt (PCA1-LF1): waar de andere auto's zijn, voor de spotter, de gloed naast de auto en
-- de gaten op de HUD. Het gedeelde geheugen van AC kent alleen je eigen auto; zonder dit ziet PitCrew in AC niemand
-- anders. Alleen lezen, zoals alles hier. Auto 0 is je eigen auto: PitCrew legt de anderen ten opzichte daarvan neer.
local function liveField()
  local sim = ac.getSim()
  if not sim or read(sim, 'isReplayActive') ~= false or read(sim, 'isPaused') ~= false then return 'null' end
  local parts = { '"v":1', '"replay":false' }
  field(parts, 'started', jsonBool(read(sim, 'isSessionStarted')))
  field(parts, 'track', jsonString(call(ac.getTrackID)))
  field(parts, 'layout', jsonString(call(ac.getTrackLayout)))
  field(parts, 'trackLength', jsonNumber(read(sim, 'trackLengthM')))
  local cars = fieldCars(sim, true)
  if not cars or #cars < 2 then return 'null' end -- alleen op de baan: niets te melden
  field(parts, 'cars', '[' .. table.concat(cars, ',') .. ']')
  return '{' .. table.concat(parts, ',') .. '}'
end

local function trackLimits()
  local sim, car = ac.getSim(), ac.getCar(0)
  if not sim or not car or read(car, 'physicsAvailable') ~= true
      or read(car, 'isActive') ~= true or read(sim, 'isPaused') ~= false
      or read(sim, 'isReplayActive') ~= false then return 'null' end
  local parts = { '"v":1', '"physics":true', '"active":true', '"paused":false', '"replay":false' }
  field(parts, 'track', jsonString(call(ac.getTrackID)))
  field(parts, 'layout', jsonString(call(ac.getTrackLayout)))
  field(parts, 'car', jsonString(call(ac.getCarID, 0)))
  local timestamp = read(car, 'timestamp')
  field(parts, 'time', jsonNumber(type(timestamp) == 'number' and timestamp / 1000 or nil))
  field(parts, 'simTimeMs', jsonNumber(read(sim, 'time')))
  field(parts, 'simFrame', jsonNumber(read(sim, 'frame')))
  field(parts, 'splinePosition', jsonNumber(read(car, 'splinePosition')))
  field(parts, 'lapCount', jsonNumber(read(car, 'lapCount')))
  field(parts, 'lapTimeMs', jsonNumber(read(car, 'lapTimeMs')))
  field(parts, 'wheelsOutside', jsonNumber(read(car, 'wheelsOutside')))
  field(parts, 'allowedTyresOut', jsonNumber(read(sim, 'allowedTyresOut')))
  field(parts, 'penaltiesEnabled', jsonBool(read(sim, 'penaltiesEnabled')))
  field(parts, 'lapValid', jsonBool(read(car, 'isLapValid')))
  field(parts, 'lastLapValid', jsonBool(read(car, 'isLastLapValid')))
  field(parts, 'lapCuts', jsonNumber(read(car, 'lapCutsCount')))
  field(parts, 'lastLapCuts', jsonNumber(read(car, 'lastLapCutsCount')))
  -- CSP ac.PenaltyType is distinct from native AC PenaltyMode.
  field(parts, 'penaltyType', jsonNumber(read(car, 'currentPenaltyType')))
  field(parts, 'penaltyParameter', jsonNumber(read(car, 'currentPenaltyParameter')))
  field(parts, 'bodySize', jsonVector(read(car, 'aabbSize'))) -- no average-car fallback
  local sides = call(ac.getTrackAISplineSides, read(car, 'splinePosition'))
  field(parts, 'aiLeft', jsonNumber(read(sides, 'x')))
  field(parts, 'aiRight', jsonNumber(read(sides, 'y')))
  local wheels = read(car, 'wheels')
  local encodedWheels = {}
  for i = 0, 3 do
    local wheel, values = read(wheels, i), {}
    field(values, 'contact', jsonVector(read(wheel, 'contactPoint')))
    field(values, 'position', jsonVector(read(wheel, 'position')))
    field(values, 'normal', jsonVector(read(wheel, 'contactNormal')))
    field(values, 'outside', jsonVector(read(wheel, 'outside')))
    field(values, 'width', jsonNumber(read(wheel, 'tyreWidth')))
    field(values, 'radius', jsonNumber(read(wheel, 'tyreRadius')))
    field(values, 'valid', jsonBool(read(wheel, 'surfaceValidTrack')))
    field(values, 'section', jsonNumber(read(wheel, 'surfaceSectionIndex')))
    field(values, 'origin', jsonNumber(read(wheel, 'surfaceOriginIndex')))
    field(values, 'type', jsonNumber(read(wheel, 'surfaceType')))
    field(values, 'extendedType', jsonNumber(read(wheel, 'surfaceExtendedType')))
    field(values, 'pitlane', jsonBool(read(wheel, 'surfacePitlane')))
    field(values, 'grip', jsonNumber(read(wheel, 'surfaceGrip')))
    encodedWheels[#encodedWheels + 1] = '{' .. table.concat(values, ',') .. '}'
  end
  field(parts, 'wheels', '[' .. table.concat(encodedWheels, ',') .. ']')
  return '{' .. table.concat(parts, ',') .. '}'
end

-- Afstand van het midden tot de carrosserie in een richting, voor een auto als
-- rechthoek. Daarmee wordt een gemeten straal echte speling: wat er naast de auto past.
local function bodyRadius(angleRad, halfLength, halfWidth)
  local c, s = math.abs(math.cos(angleRad)), math.abs(math.sin(angleRad))
  local rc = c > 1e-4 and halfLength / c or math.huge
  local rs = s > 1e-4 and halfWidth / s or math.huge
  return math.min(rc, rs)
end

-- Maten van de auto; bij twijfel die van een gemiddelde auto.
local function halfSize(car)
  local size = car.aabbSize
  local w = size and size.x or 0
  local l = size and size.z or 0
  if not (w > 0.5) then w = 1.9 end
  if not (l > 1.0) then l = 4.4 end
  return w * 0.5, l * 0.5, w, l
end

-- Ruimte rond de auto: per hoek een korte straal naar de baan. De straal begint een
-- halve meter boven de auto en gaat horizontaal; een treffer met een normaal die
-- rechtop staat is de grond en telt niet mee.
local function senseWalls(car, out, halfWidth, halfLength)
  local look, side = car.look, car.side
  local lx, lz = look.x, look.z
  local flen = math.sqrt(lx * lx + lz * lz)
  if flen < 0.01 then return end -- recht omhoog of omlaag: plat meten heeft geen zin
  lx, lz = lx / flen, lz / flen

  local sx, sz = side.x, side.z
  local slen = math.sqrt(sx * sx + sz * sz)
  if slen < 0.01 then return end
  sx, sz = sx / slen, sz / slen

  local origin = vec3(car.position.x, car.position.y + 0.5, car.position.z)
  local nearest, nearestAngle = math.huge, 0
  for i = 1, #SENSE_ANGLES do
    local deg = SENSE_ANGLES[i]
    local rad = math.rad(deg)
    local c, s = math.cos(rad), math.sin(rad)
    local radius = bodyRadius(rad, halfLength, halfWidth)
    local maxDist = radius + SENSE_RANGE
    local dir = vec3(lx * c + sx * s, 0, lz * c + sz * s)
    local d = physics.raycastTrack(origin, dir, maxDist, hitPoint, hitNormal)
    if d and d >= 0 and d < maxDist - 0.01 and math.abs(hitNormal.y) < GROUND_NORMAL_Y then
      local clear = math.max(0, d - radius)
      if clear < nearest then nearest, nearestAngle = clear, deg end
      if deg == 90 then out.wr = clear elseif deg == -90 then out.wl = clear end
    end
  end
  if nearest < math.huge then
    out.wn, out.wb = nearest, nearestAngle
  end
end

-- De dichtstbijzijnde andere auto, uitgedrukt in onze eigen assen. worldToLocal doet
-- het rekenwerk: x opzij, z vooruit (dezelfde afspraak die AC voor acceleration gebruikt).
local function senseCars(car, out, halfWidth, halfLength)
  local sim = ac.getSim()
  if not sim then return end

  local count, best, bestDist = 0, nil, math.huge
  for i = 0, sim.carsCount - 1 do
    local other = ac.getCar(i)
    if other and other.index ~= car.index and other.isActive and other.isConnected then
      count = count + 1
      local dx = other.position.x - car.position.x
      local dy = other.position.y - car.position.y
      local dz = other.position.z - car.position.z
      local d = math.sqrt(dx * dx + dy * dy + dz * dz)
      if d < bestDist then best, bestDist = other, d end
    end
  end
  out.oc = count
  if not best or bestDist > OTHER_RANGE then return end

  local rel = car.worldToLocal:transformPoint(best.position)
  local bearing = math.atan2(rel.x, rel.z)
  local theirLook = car.worldToLocal:transformVector(best.look)

  -- Ruimte tussen de carrosserieën: hart-op-hart min beide carrosserieën in de richting
  -- waarin ze elkaar zien. Van de ander kennen we de maten ook, dus die gebruiken we.
  local otherHalfWidth, otherHalfLength = halfSize(best)
  local backRel = best.worldToLocal:transformPoint(car.position)
  local backBearing = math.atan2(backRel.x, backRel.z)
  out.og = math.max(0, bestDist - bodyRadius(bearing, halfLength, halfWidth)
                                - bodyRadius(backBearing, otherHalfLength, otherHalfWidth))
  out.ob = math.deg(bearing)
  out.oh = math.deg(math.atan2(theirLook.x, theirLook.z))
  out.os = best.speedMs or (best.speedKmh / 3.6)

  -- Naderingssnelheid: + is dichterbij komen.
  if bestDist > 0.01 then
    local dx = best.position.x - car.position.x
    local dy = best.position.y - car.position.y
    local dz = best.position.z - car.position.z
    local rvx = car.velocity.x - best.velocity.x
    local rvy = car.velocity.y - best.velocity.y
    local rvz = car.velocity.z - best.velocity.z
    out.ocl = (rvx * dx + rvy * dy + rvz * dz) / bestDist
  end

  -- Zijn drifthoek uit zijn eigen lokale snelheid (x opzij, z vooruit). Het teken volgt
  -- de afspraak van AC; PitCrew kijkt alleen naar de grootte.
  local lv = best.localVelocity
  if lv and out.os > 1 then
    out.osl = math.deg(math.atan2(lv.x, lv.z))
  end
end

local function connect()
  if socket ~= nil then return end
  socket = web.socket('ws://127.0.0.1:' .. PORT .. '/pitcrew', nil, function(data)
    -- Elk antwoord van PitCrew is het bewijs dat de verbinding staat.
    connected = true
    lastError = nil
  end, {
    encoding = 'utf8',
    reconnect = true,
    onError = function(err)
      connected = false
      lastError = tostring(err)
    end,
    onClose = function()
      connected = false
      socket = nil
    end,
  })
end

local function build(car)
  local halfWidth, halfLength, width, length = 0, 0, 0, 0
  if car then halfWidth, halfLength, width, length = halfSize(car) end
  -- Niets gemeten is -1, niet 0: nul zou "raakt de muur" betekenen.
  local out = { wl = -1, wr = -1, wn = -1, wb = 0, oc = 0, og = -1, ob = 0, oh = 0,
                ocl = 0, os = 0, osl = 0 }
  if car and read(ac.getSim(), 'isReplayActive') ~= true and not senseFailed and car.speedKmh >= SENSE_MIN_SPEED_KMH then
    local ok, err = pcall(senseWalls, car, out, halfWidth, halfLength)
    if ok then ok, err = pcall(senseCars, car, out, halfWidth, halfLength) end
    if not ok then
      senseFailed = true
      lastError = tostring(err)
      ac.log('PitCrew meet de omgeving niet meer: ' .. tostring(err))
    end
  end
  sequence = sequence + 1
  -- Proximity may concern a focused opponent. Limits always concern user car 0,
  -- whose canonical IDs match AC shared memory. Failure keeps only this extension unknown.
  local limitsOk, limits = pcall(trackLimits)
  if not limitsOk then limits = 'null' end
  local replayOk, replay = pcall(replayField)
  if not replayOk then replay = 'null' end
  if #replay > 48000 then replay = 'null' end -- preserve room for proximity and TL1 inside the bounded WebSocket frame
  -- Het veld tijdens het rijden: om het andere bericht (15 keer per seconde), PitCrew rekent ertussen door. Een fout
  -- hierin zet alleen dit deel voorgoed uit; de rest van het bericht blijft zoals het was.
  local live = 'null'
  if not liveFailed and replay == 'null' and sequence % LIVE_FIELD_EVERY == 0 then
    local liveOk, value = pcall(liveField)
    if liveOk and type(value) == 'string' and #value <= 48000 then live = value
    elseif not liveOk then
      liveFailed = true
      lastError = tostring(value)
      ac.log('PitCrew stuurt het veld niet meer: ' .. tostring(value))
    end
  end
  return string.format(
    '{"m":"PCA1","s":%d,"wl":%.2f,"wr":%.2f,"wn":%.2f,"wb":%.1f,"oc":%d,"og":%.2f,' ..
    '"ob":%.1f,"oh":%.1f,"ocl":%.2f,"os":%.2f,"osl":%.1f,"vw":%.2f,"vl":%.2f,"tl":%s,"rf":%s,"lf":%s}',
    sequence, out.wl, out.wr, out.wn, out.wb, out.oc, out.og, out.ob, out.oh,
    out.ocl, out.os, out.osl, width, length, limits, replay, live)
end

function script.update(dt)
  local sim = ac.getSim()
  if not sim then return end
  local replay = read(sim, 'isReplayActive') == true
  if not replay and (not sim.isLive or sim.isPaused) then return end

  -- Pausing playback can make dt zero. This fallback schedules only a transport heartbeat, never a race-clock advance.
  local elapsed = type(dt) == 'number' and dt == dt and dt > 0 and dt < math.huge and dt or 1 / 60
  sendTimer = sendTimer + elapsed
  if sendTimer < 1 / SEND_HZ then return end
  sendTimer = 0

  local focus = read(sim, 'focusedCar')
  local car = ac.getCar(type(focus) == 'number' and focus >= 0 and focus or 0)
  if not car and not replay then return end

  -- Ook verbinden en sturen als je stilstaat: dan klopt wat het venster zegt, en zie je
  -- meteen of PitCrew luistert. Alleen het meten slaan we over - dat kost stralen.
  connect()
  if socket == nil then return end

  local ok, err = pcall(function() socket(build(car)) end)
  if ok then
    sent = sent + 1
    lastError = nil
  else
    lastError = tostring(err)
  end
end

function script.windowMain()
  ui.text('PitCrew-koppeling')
  ui.separator()
  if connected then
    ui.textColored('Verbonden met PitCrew', rgbm(0.3, 1, 0.6, 1))
  elseif socket == nil then
    ui.textColored('Nog niet geprobeerd - stap in en ga rijden', rgbm(1, 0.8, 0.4, 1))
  else
    ui.textColored('Niet verbonden - staat PitCrew aan?', rgbm(1, 0.7, 0.3, 1))
  end
  ui.text(string.format('Verstuurd: %d berichten', sent))
  if senseFailed then
    ui.textColored('Meten staat uit na een fout', rgbm(1, 0.4, 0.4, 1))
  end
  if lastError then
    ui.textWrapped('Laatste fout: ' .. lastError)
  end
  ui.separator()
  if liveFailed then
    ui.textColored('Het veld sturen staat uit na een fout', rgbm(1, 0.4, 0.4, 1))
  end
  ui.textWrapped('Stuurt hoeveel ruimte er om je auto heen is en waar de andere ' ..
                 "auto's rijden. De rest leest PitCrew uit het gedeelde geheugen.")
end
