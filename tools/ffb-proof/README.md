# Proef: PitCrew tussen game en stuur

Beantwoordt één vraag voordat er een echte functie komt: kan een game een virtueel stuur aansturen terwijl PitCrew het echte
stuur voedt, zonder merkbare vertraging en ook met anti-cheat? Staat los van de app.

```
game --FFB--> vJoy (virtueel stuur) --> mixer --> begrenzer --> Simagic
game <--stuur en knoppen-- vJoy <------------------------------ Simagic
```

## Veiligheid

Alle kracht gaat door `ForceLimiter`. Standaard 10% van de volle kracht, nooit boven 50%, ook niet met een hogere `--max`. De
kracht bouwt in 2 seconden op, mag niet springen en valt weg als de game 0,5 seconde niets stuurt. De noodstop zit niet op het stuur, want een wild draaiend stuur is niet te bedienen: kies een toets (`--stop-key F12`) of een knop
op een ander apparaat (`--stop-device <naam> --stop-button N`). Die stopt de kracht blijvend, tot je de tool opnieuw start.
`FfbProof stoptest` toont wat de tool binnenkrijgt, ook met de game in de voorgrond. `pass` start niet zonder gekozen stop: tijdens een
rit in LMU (6 november) bereikte Pause/Break de tool niet. Het krachteffect leeft 100 ms en moet steeds vernieuwd worden: hangt
of crasht de tool, dan hoort het stuur zelf los te laten. `pulse` controleert dat, want dat hangt van de stuurdriver af.

Let op bij `pass`: de richting is van game tot tool bewezen met `fakegame` (5 november), maar nog niet op een echt stuur. Trekt
het stuur weg van het midden in plaats van ernaartoe, druk dan op Pause/Break en meld het.

Waarom `fakegame` er is: de vJoy-bibliotheek geeft negatieve waarden door zonder teken (-2000 komt binnen als 63536). Dat zou een
volle kracht de verkeerde kant op zijn. `VJoyFfbReader.Signed` vangt dat op; gebruik die voor elke waarde met een teken.

## De vJoy-driver kan Windows laten crashen

vJoy 2.2.2.0 geeft een blue screen (`vjoy.sys`, 0x3B) zodra een programma het ruwe vJoy-apparaat opent zonder apparaatnaam
erachter. Op Station gebeurde dat op 10 november 2026; zie `Docs/VJOY-BLUESCREEN-2026-11-10.md`. Een herstelde driver is er niet.

- Loop op een pc waar vJoy aan staat nooit de apparaatnamen af. In Git Bash (ook de Bash-tool van Claude Code): geen `find /`,
  `ls -R /proc`, `stat /proc/sys/Device/*` of iets wat `/proc/sys` raakt. Open geen `\\.\GLOBALROOT\Device\...` van vJoy.
  Zoek bestanden met PowerShell, Glob of Grep.
- Zet vJoy uit als je de proef niet draait: Apparaatbeheer, "vJoy Device", uitschakelen. In de app doet het vinkje "Houd vJoy
  uit zolang de force feedback uit staat" dat vanzelf; deze losse tool niet.
- Sla je werk op voordat je vJoy aanzet.

## Voorbereiden (eenmalig)

1. Zet het stuur aan.
2. Installeer vJoy 2.2.2.0: `vJoySetup_v2.2.2.0_Win10_Win11.exe` (5,3 MB) van
   [BrunnerInnovation/vJoy](https://github.com/BrunnerInnovation/vJoy/releases/tag/v2.2.2.0). Andere versies weigert de tool,
   omdat de krachtgegevens per versie anders zijn opgebouwd.
3. Open **Configure vJoy**: apparaat 1, as X aan, 128 knoppen, **Enable Effects** aan met alle effecten.
4. HidHide is nog niet nodig, zolang de game het echte stuur niet zelf opeist. Staat HidHide-cloaking later aan, zet dan
   `FfbProof.exe` op de toegestane lijst, anders ziet de tool het stuur niet.

## Stappen

Vanuit `tools/ffb-proof/FfbProof`, de exe staat in `bin/Debug/net10.0-windows`. Logbestanden staan in
`%LOCALAPPDATA%\PitCrew\ffb-proof`.

| Stap | Opdracht | Wat het doet | Klaar als |
|---|---|---|---|
| 1 | `FfbProof selftest` | rekent alles na, zonder hardware | alles geslaagd |
| 2 | `FfbProof probe` | toont stuur en vJoy, raakt niets aan | stuur, 1 actuator en vJoy zichtbaar |
| 2b | `FfbProof listen --seconds 19 --report 1`, 2 s later `FfbProof fakegame` | bekende effecten op vJoy, geen kracht op het stuur | gelezen krachten en tekens kloppen |
| 3 | `FfbProof listen` | game op vJoy, geen kracht op het stuur | log toont pakketten en krachten |
| 3b | `FfbProof range` | meet hoeveel van de stuuras echt gebruikt wordt, geen kracht | links en rechts bereikt |
| 4 | `FfbProof pulse` | kleine kracht zonder game | twee richtingen, laat daarna vanzelf los |
| 4b | `FfbProof latency` | kleine stapjes direct en via vJoy, stuur licht vast en in het midden | toont wat de tool toevoegt |
| 5 | `FfbProof pass` | game-FFB door naar het stuur, begrensd op 10% | voelt goed, loop p99 onder 5 ms |

Stap 3 en 5: **start de tool vóór de game.** Een game maakt zijn effecten alleen bij het opstarten; start de tool later, dan komt
er geen kracht door (de tool waarschuwt dan). Sluit SimHub als het stuur niet gevonden of niet vrij is, en koppel in de game **besturing en
force feedback aan vJoy**. De pedalen blijven gewoon de P1000. Start in stap 5 stilstaand, handen op het stuur.

Volgorde per game: AC, RaceRoom, AMS2, ACC, en als laatste LMU, ook online, voor de anti-cheat. Controleer vooraf of de game
met de online-regels van die server mag.

## Wat de log laat zien

Een lus van 15 ms of langer krijgt een eigen regel `hitch`: welk deel de tijd kostte (`read`, `feed`, `mix`, `wheel`, `report`,
`sleep`), hoe lang het laatste gamepakket geleden was en hoeveel garbage collections er waren. `game gap max` is het grootste gat
in de pakketten terwijl er kracht was. `--priority high` draait de tool met hoge prioriteit. Een bestand `stop` in de logmap
beëindigt de run netjes, inclusief de samenvatting.

Elke 5 seconden: hoe regelmatig de lus loopt, wat de aanroep naar het stuur kost, hoe hard de game stuurt (p50, p95, piek, deel
op volle schaal) en wat er echt naar het stuur ging. Aan het eind staan alle pakketsoorten per game, inclusief de richting. Dat
is de basis om games straks gelijk te trekken. "Sent but NOT mixed" noemt wat de game gebruikt en de proef nog niet doet
(Inertia, Custom, Envelope).

De vertraging is hier alleen die binnen de tool: ongeveer de lusduur plus de aanroep. De volledige keten van game tot stuur
is niet gemeten; dat beoordeel je in stap 5 op gevoel, met en zonder de tool.
