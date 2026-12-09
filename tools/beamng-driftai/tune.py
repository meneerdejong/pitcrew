"""Afstelgereedschap voor de drift-AI in BeamNG.

BeamNG heeft een ingebouwde MCP-server (lua/ge/extensions/mcp/). Daarmee kunnen we
Lua draaien in de game-engine en in de VM van een voertuig, zonder het spel te
verlaten of een mod opnieuw te installeren. Dat maakt afstellen een kwestie van
seconden in plaats van herstarten.

Gebruik (vanuit App/):
    python tools/beamng-driftai/tune.py status
    python tools/beamng-driftai/tune.py signs        # teken van de gierhoeksnelheid meten
    python tools/beamng-driftai/tune.py spawn        # tweede auto neerzetten
    python tools/beamng-driftai/tune.py target 74731 # die auto aansturen (blijft staan)
    python tools/beamng-driftai/tune.py start 25 1   # cirkel, straal 25 m, linksom
    python tools/beamng-driftai/tune.py eight 25 1   # acht, elk rondje de andere kant op
    python tools/beamng-driftai/tune.py staged cirkel 20 34 2 40 50 3 3 1  # eerst bak 2, dan bak 3
    python tools/beamng-driftai/tune.py set slipTargetDeg=40 speed=50
    python tools/beamng-driftai/tune.py watch 10     # 10 seconden meekijken
    python tools/beamng-driftai/tune.py flip         # overgang naar de andere kant
    python tools/beamng-driftai/tune.py pull 0.4     # handrem erbij
    python tools/beamng-driftai/tune.py debug 1      # meer in beamng.log
    python tools/beamng-driftai/tune.py record 180 6 # jouw lijn opnemen terwijl je rijdt
    python tools/beamng-driftai/tune.py play 25 1    # die lijn narijden (1 = niet driften)
    python tools/beamng-driftai/tune.py logs 40
    python tools/beamng-driftai/tune.py stop

Het spel moet draaien en de PitCrew-koppeling moet bijgewerkt zijn (de mod-zip bevat
sinds 0.8.2 ook pitcrewDriftAi.lua).
"""
import json
import os
import sys
import time
import urllib.error
import urllib.request

URL = 'http://127.0.0.1:29292/mcp'
_id = [0]


def call(tool, **args):
    """Roept een MCP-tool aan en geeft de tekst terug."""
    _id[0] += 1
    body = json.dumps({'jsonrpc': '2.0', 'id': _id[0], 'method': 'tools/call',
                       'params': {'name': tool, 'arguments': args}}).encode()
    request = urllib.request.Request(URL, data=body, headers={'Content-Type': 'application/json'})
    try:
        with urllib.request.urlopen(request, timeout=10) as response:
            payload = json.loads(response.read())
    except (urllib.error.URLError, TimeoutError) as error:
        raise SystemExit(f'BeamNG niet bereikbaar op {URL} ({error}). Draait het spel?')
    if 'error' in payload:
        raise SystemExit(f'MCP-fout: {payload["error"]}')
    content = payload['result']['content']
    return content[0]['text'] if content else ''


# Welk voertuig we aansturen. None = het voertuig waar de speler in zit.
#
# Elke aanroep is een nieuw proces, dus onthouden we het in een bestandje. Anders
# gold "target" alleen voor die ene aanroep en stuurde het commando erna weer de auto
# van de speler aan - en die zit daar zelf in.
TARGET = [None]
TARGET_FILE = os.path.join(os.environ.get('TEMP', '.'), 'pitcrew-driftauto.txt')


def load_target():
    if os.path.exists(TARGET_FILE):
        text = open(TARGET_FILE, encoding='utf-8').read().strip()
        TARGET[0] = int(text) if text else None


def vehicle_lua(code, wait=0.35):
    """Draait Lua in de VM van een voertuig. De MCP-server geeft het resultaat van de
    VORIGE aanroep terug, dus we sturen hem twee keer en lezen de tweede."""
    args = {'code': code}
    if TARGET[0] is not None:
        args['id'] = TARGET[0]
    call('run_lua_vehicle', **args)
    time.sleep(wait)
    return call('run_lua_vehicle', **args)


def cmd_status():
    print(call('get_status'))
    print(vehicle_lua('return pitcrewDriftAi and pitcrewDriftAi.status() or "niet geladen"'))


def cmd_push():
    """Stuurt het lua-bestand uit de repo rechtstreeks de voertuig-VM in.

    Zo hoeft de mod niet opnieuw geinstalleerd te worden en hoeft het spel niet dicht:
    het bestand eindigt op `return M`, dus we laden het als chunk en hangen het
    resultaat onder de globale naam. De hook-cache van BeamNG onthoudt functiewaarden,
    dus die moet er daarna langs (extensions.hookUpdate).
    """
    import os
    here = os.path.dirname(os.path.abspath(__file__))
    path = os.path.join(here, '..', '..', 'PitCrew.Services', 'Integrations', 'BeamNG',
                        'pitcrew_driftai.lua')
    with open(path, encoding='utf-8') as handle:
        source = handle.read()
    # [==[ ... ]==] als lange string, zodat haakjes en aanhalingstekens in de code
    # niets uitmaken. Een lange string mag niet met een ] beginnen, vandaar de newline.
    code = (
        'local chunk, err = loadstring([==[\n' + source + '\n]==], "pitcrewDriftAi") '
        'if not chunk then return "laadfout: " .. tostring(err) end '
        'local ok, mod = pcall(chunk) '
        'if not ok then return "fout bij uitvoeren: " .. tostring(mod) end '
        # Op de GEREGISTREERDE tabel schrijven (extensions.pitcrewDriftAi), niet op de
        # globale. Dat zijn na een herladen van het voertuig twee verschillende tabellen:
        # de hook loopt langs resolvedModules en kijkt dus alleen naar de geregistreerde.
        # Op de globale schrijven zag er goed uit en deed niets - updateGFX daar was nog
        # steeds nop, en nop wordt door de hook overgeslagen.
        # Op een vers voertuig (andere map, nieuw gespawnd) bestaat geen van beide, en
        # dan liep dit stuk op een nil. Dus desnoods zelf een tabel maken; de haken
        # hieronder hangen er daarna gewoon aan.
        'local target = extensions.pitcrewDriftAi or pitcrewDriftAi or {} '
        'for k, v in pairs(mod) do target[k] = v end '
        'target.updateGFX = target.update '
        'pitcrewDriftAi = target '
        'if extensions then extensions.pitcrewDriftAi = target end '
        'if extensions and extensions.hookUpdate then extensions.hookUpdate("updateGFX") end '
        # De extensie-hook van BeamNG is niet warm bij te werken: hij bewaart
        # functiewaarden uit resolvedModules en die lijst blijft naar de oude kopie
        # wijzen. Dus haken we ergens in dat main.lua elke frame aanroept.
        #
        # We hangen aan ai.updateGFX, dat main.lua elke frame aanroept - en nog voor
        # input.updateGFX, precies waar stuurinvoer hoort. BeamNG zet die functie bij een
        # reset of een moduswissel terug naar zijn eigen versie, en dan rijdt er
        # stilletjes niets meer. Daarom kijken we of onze eigen wrapper er nog hangt en
        # haken we anders opnieuw in. Vergelijken op de functie zelf, niet op een vlag:
        # die vlag bleef "ingehaakt" zeggen terwijl de wrapper allang vervangen was.
        # Aan de natuurkundestap hangen, niet aan het beeld. Het beeld loopt op de
        # snelheid van de pc, en bij een versnelde simulatie krijgt de regelaar per
        # GESIMULEERDE seconde minder beurten: gemeten 56 per seconde op 1x tegen 14
        # op 4x, met een dt die op 0,05 werd afgekapt. Dan regelt hij iets anders dan
        # hij denkt, en dat maakte versneld afstellen waardeloos.
        #
        # onPhysicsStep loopt op 2000 Hz; dat is veel meer dan nodig, dus we tellen op
        # tot een vaste stap en roepen de regelaar op een vast tempo in simulatietijd
        # aan. Frametempo en tijdschaal doen er dan niet meer toe.
        'if ai.updateGFX ~= pitcrewWrapper then '
        '  local prev = ai.updateGFX '
        '  pitcrewWrapper = function(dt) prev(dt) end '
        '  ai.updateGFX = pitcrewWrapper '
        'end '
        # De globale onPhysicsStep opnieuw toewijzen doet niets: de engine bewaart die
        # verwijzing, net als bij de extensie-hook. powertrain.update is wel een veld
        # in een tabel, en dat wordt per natuurkundestap aangeroepen - gemeten 2027 keer
        # per seconde. Daar hangen we aan, met een opteller zodat de regelaar zelf op
        # een vast tempo in simulatietijd draait.
        'pitcrewStep = pitcrewStep or 0.01 '
        'if powertrain and powertrain.update ~= pitcrewPhysWrapper then '
        '  local prevPhys = powertrain.update '
        '  pitcrewAccum = 0 '
        '  pitcrewPhysWrapper = function(dtSim, ...) '
        '    prevPhys(dtSim, ...) '
        '    pitcrewAccum = pitcrewAccum + (dtSim or 0) '
        '    if pitcrewAccum >= pitcrewStep then '
        '      local d = pitcrewAccum '
        '      pitcrewAccum = 0 '
        '      if pitcrewDriftAi and pitcrewDriftAi.update then pitcrewDriftAi.update(d) end '
        '    end '
        '  end '
        '  powertrain.update = pitcrewPhysWrapper '
        'end '
        'return "geduwd, op de natuurkundestap"')
    print(vehicle_lua(code, wait=0.6))


def cmd_load():
    print(vehicle_lua("extensions.load('pitcrewDriftAi') "
                      "return pitcrewDriftAi and 'geladen' or 'NIET gevonden - mod bijwerken?'"))


def cmd_signs():
    """Meet het teken van obj:getYawAngularVelocity() bij linksom sturen.

    In BeamNG is een positieve stuurinvoer naar rechts. We sturen dus even naar links
    en kijken welk teken de gierhoeksnelheid dan heeft; dat zetten we in SIGN_YAW.
    """
    print('Even naar links sturen en meten... (de auto moet rijden)')
    call('inject_input', event='steering', value=-0.5)
    time.sleep(1.2)
    result = vehicle_lua('return string.format("%.3f", obj:getYawAngularVelocity())')
    call('inject_input', event='steering', value=0)
    print('gierhoeksnelheid bij linksom sturen:', result)
    print('Positief -> SIGN_YAW = 1, negatief -> SIGN_YAW = -1')


def cmd_spawn(model='etk800'):
    """Zet een tweede auto neer. add=true, anders vervangt hij die van de speler."""
    print(call('spawn', model=model, add=True))
    time.sleep(2.5)
    print(call('get_vehicles'))
    print('Let op: BeamNG zet je meestal in de nieuwe auto. Gebruik "target <id>" om de '
          'drift-AI op een specifieke auto te zetten.')


MARK = os.path.join(os.environ.get('TEMP', '.'), 'pitcrew-driftplek.json')


def _target_args():
    return {'id': TARGET[0]} if TARGET[0] is not None else {}


def cmd_mark():
    """Onthoudt waar de auto nu staat als vaste testplek."""
    pose = call('get_position', **_target_args())
    with open(MARK, 'w', encoding='utf-8') as handle:
        handle.write(pose)
    print('plek onthouden:', pose[:120])


def cmd_home():
    """Repareert de auto en zet hem terug op de onthouden plek."""
    vehicle_lua('if pitcrewDriftAi then pitcrewDriftAi.stop() end return "uit"', wait=0.2)
    if not os.path.exists(MARK):
        print('nog geen plek onthouden - draai eerst "mark"')
        return
    with open(MARK, encoding='utf-8') as handle:
        pose = json.loads(handle.read())
    # get_position zet het id in de pose; dat zou botsen met het id dat we zelf
    # meegeven. Het ingestelde doel gaat voor, anders de auto waar de plek van is.
    saved = pose.pop('id', None)
    args = _target_args()
    if not args and saved is not None:
        args['id'] = saved
    call('set_position', **pose, **args)
    time.sleep(1.2)
    print(call('get_status')[:160])


def cmd_target(vehicle_id=None):
    TARGET[0] = int(vehicle_id) if vehicle_id is not None else None
    with open(TARGET_FILE, 'w', encoding='utf-8') as handle:
        handle.write('' if TARGET[0] is None else str(TARGET[0]))
    print(f'stuurt nu {TARGET[0] if TARGET[0] is not None else "het speler-voertuig"} aan')


def cmd_start(radius='25', direction='1'):
    cmd_load()
    print(vehicle_lua(f'pitcrewDriftAi.startCircleHere({radius}, {direction}) '
                      f'return pitcrewDriftAi.status()'))


def cmd_eight(radius='25', direction='1'):
    """Acht: dezelfde cirkel, maar na elk rondje de andere kant op."""
    cmd_load()
    print(vehicle_lua(f'pitcrewDriftAi.startEightHere({radius}, {direction}) '
                      f'return pitcrewDriftAi.status()'))


def cmd_route(road='DR62', speed=None, direction='1', cruise='0'):
    """Rijdt een rondgaande route langs de knopen van een weg uit de navgraph.

    De knopen worden op hoek rond hun eigen zwaartepunt gezet, niet op hun
    koppelingen. Die koppelingen lopen namelijk dood zodra er een kruising tussen
    zit: de volgorde sprong dan van de zuidkant terug naar de oostkant, en de auto
    keerde midden op de baan om.
    """
    import math
    nav = json.loads(call('get_navgraph', near={'x': 265.0, 'y': -160.0, 'z': 143.0},
                          radius=500, maxNodes=6000))
    nodes = [n for n in nav['nodes'] if n['name'].startswith(road + '_')]
    if len(nodes) < 3:
        raise SystemExit(f'te weinig knopen voor {road}')
    cx = sum(n['pos']['x'] for n in nodes) / len(nodes)
    cy = sum(n['pos']['y'] for n in nodes) / len(nodes)
    nodes.sort(key=lambda n: math.atan2(n['pos']['y'] - cy, n['pos']['x'] - cx))
    if str(direction) in ('-1', 'rechts'):
        nodes.reverse()
    pts = [f'{n["pos"]["x"]:.1f},{n["pos"]["y"]:.1f}' for n in nodes]
    print(f'{road}: {len(pts)} knopen, zwaartepunt ({cx:.0f},{cy:.0f})')
    print('  ' + ' '.join(pts))
    cmd_load()
    extra = f'pitcrewDriftAi.setConfig{{speed={float(speed)}}} ' if speed else ''
    cr = 'true' if str(cruise) in ('1', 'ja', 'cruise') else 'false'
    print(vehicle_lua(extra + 'pitcrewDriftAi.startRoute({' + ','.join(pts) + '}, true, '
                      + cr + ') return pitcrewDriftAi.status()', wait=0.6))


ROUTE_FILE = os.path.join(os.environ.get('TEMP', '.'), 'pitcrew-driftroute.json')


def cmd_trail(gap='7.5', who=None):
    """Rustig achter de speler aan blijven, op afstand. Geen drift."""
    target = int(who) if who else int(call('get_player_vehicle_id').strip())
    cmd_load()
    print(vehicle_lua(f'pitcrewDriftAi.trail({target}, {float(gap)}) '
                      'return pitcrewDriftAi.status()', wait=0.6))


def cmd_record(seconds='180', step='6', target_id=None):
    """Neemt op waar JIJ rijdt, en bewaart dat als route.

    Elke `step` meter een punt. Zo leert hij de lijn van iemand die hem kent, in
    plaats van de hartlijn uit de navgraph - die loopt midden over de weg en weet
    niets van een driftlijn.
    """
    import math
    who = int(target_id) if target_id else int(call('get_player_vehicle_id').strip())
    end = time.time() + float(seconds)
    pts, last = [], None
    print(f'opnemen van voertuig {who}, {seconds}s lang, elke {step} m een punt. Rijden maar.')
    while time.time() < end:
        try:
            v = json.loads(call('get_vehicle', id=who))
        except SystemExit:
            break
        p = v['position']
        if last is None or math.hypot(p['x'] - last[0], p['y'] - last[1]) >= float(step):
            pts.append((round(p['x'], 1), round(p['y'], 1)))
            last = (p['x'], p['y'])
            if len(pts) % 10 == 0:
                print(f'  {len(pts)} punten, laatst ({p["x"]:.0f},{p["y"]:.0f}) {v["speed"]*3.6:.0f} km/h')
        time.sleep(0.25)
    with open(ROUTE_FILE, 'w', encoding='utf-8') as handle:
        handle.write(json.dumps(pts))
    print(f'klaar: {len(pts)} punten bewaard in {ROUTE_FILE}')


def cmd_play(speed=None, cruise='1'):
    """Rijdt de opgenomen route."""
    if not os.path.exists(ROUTE_FILE):
        raise SystemExit('nog niets opgenomen - draai eerst "record"')
    with open(ROUTE_FILE, encoding='utf-8') as handle:
        pts = json.loads(handle.read())
    if len(pts) < 3:
        raise SystemExit(f'te weinig punten ({len(pts)})')
    flat = ','.join(f'{x},{y}' for x, y in pts)
    print(f'{len(pts)} punten')
    cmd_load()
    extra = f'pitcrewDriftAi.setConfig{{speed={float(speed)}}} ' if speed else ''
    cr = 'true' if str(cruise) in ('1', 'ja', 'cruise') else 'false'
    print(vehicle_lua(extra + 'pitcrewDriftAi.startRoute({' + flat + '}, true, ' + cr + ') '
                      'return pitcrewDriftAi.status()', wait=0.6))


def cmd_scan():
    """Wat er om de auto heen staat: 16 stralen rondom, horizontaal."""
    cmd_load()
    print(vehicle_lua('return pitcrewDriftAi.scan()', wait=0.6))


def cmd_staged(kind, r1, s1, g1, r2, s2, g2, laps='3', direction='1'):
    """Oefening in twee stappen: eerst `laps` rondjes in bak g1 op straal r1 en
    snelheid s1, daarna dezelfde figuur in bak g2 op r2 en s2. De teller loopt door.

        tune.py staged cirkel 20 34 2 40 50 3 3 1
        tune.py staged acht   20 34 2 40 50 3 3 1
    """
    cmd_load()
    start = 'startEightHere' if kind.startswith('acht') or kind == 'eight' else 'startCircleHere'
    print(vehicle_lua(
        f'pitcrewDriftAi.setConfig{{speed={float(s1)},driveGear={float(g1)}}} '
        f'pitcrewDriftAi.{start}({float(r1)}, {direction}) '
        f'pitcrewDriftAi.setStage({int(laps)}, {float(r2)}, {float(s2)}, {float(g2)}) '
        f'return pitcrewDriftAi.status()', wait=0.6))


def cmd_follow(radius='20'):
    """Laat de AI-auto om JOU heen driften; het middelpunt schuift met je mee."""
    speler = call('get_player_vehicle_id').strip()
    cmd_load()
    print(vehicle_lua(f'pitcrewDriftAi.follow({speler}, {radius}) return pitcrewDriftAi.status()'))


def cmd_set(*pairs):
    items = []
    for pair in pairs:
        key, _, value = pair.partition('=')
        items.append(f'{key}={float(value)}')
    print(vehicle_lua('pitcrewDriftAi.setConfig{' + ','.join(items) + '} return "ok"'))


def cmd_watch(seconds='10'):
    end = time.time() + float(seconds)
    while time.time() < end:
        print(vehicle_lua('return pitcrewDriftAi and pitcrewDriftAi.status() or "uit"', wait=0.2))
        time.sleep(0.6)


def cmd_flip(direction=None):
    """Overgang naar de andere kant: van het gas, en er weer op als de kont om is."""
    arg = direction if direction is not None else ''
    print(vehicle_lua(f'pitcrewDriftAi.beginTransition({arg}) return pitcrewDriftAi.status()'))


def cmd_pull(seconds='0.4'):
    """Handrem, zoals Andre hem gebruikt: een drift rekken of hem rond trekken."""
    print(vehicle_lua(f'pitcrewDriftAi.pull({float(seconds)}) return "handrem"'))


def cmd_debug(on='1'):
    flag = 'true' if on not in ('0', 'off', 'uit') else 'false'
    print(vehicle_lua(f'pitcrewDriftAi.debug = {flag} return "debug {flag}"'))


def cmd_logs(lines='30'):
    """De laatste regels uit beamng.log, om de debugregels van de regelaar te zien."""
    call('get_logs', lines=int(lines))
    time.sleep(0.4)
    print(call('get_logs', lines=int(lines)))


def cmd_stop():
    print(vehicle_lua('if pitcrewDriftAi then pitcrewDriftAi.stop() end return "gestopt"'))


COMMANDS = {
    'status': cmd_status, 'load': cmd_load, 'push': cmd_push, 'signs': cmd_signs, 'spawn': cmd_spawn,
    'target': cmd_target, 'mark': cmd_mark, 'home': cmd_home, 'start': cmd_start, 'eight': cmd_eight, 'staged': cmd_staged, 'scan': cmd_scan, 'route': cmd_route, 'record': cmd_record, 'trail': cmd_trail, 'play': cmd_play, 'set': cmd_set, 'watch': cmd_watch,
    'follow': cmd_follow, 'flip': cmd_flip, 'pull': cmd_pull, 'debug': cmd_debug, 'logs': cmd_logs,
    'stop': cmd_stop,
}

if __name__ == '__main__':
    if len(sys.argv) < 2 or sys.argv[1] not in COMMANDS:
        raise SystemExit(__doc__)
    if sys.argv[1] != 'target':
        load_target()
    COMMANDS[sys.argv[1]](*sys.argv[2:])
