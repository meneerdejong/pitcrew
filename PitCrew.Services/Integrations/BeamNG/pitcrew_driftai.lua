-- PitCrew drift-AI voor BeamNG.drive
--
-- Laat een auto uit zichzelf driften, zodat je een tandempartner hebt om naast te
-- rijden. De ingebouwde AI van BeamNG kan dit niet: in lua/vehicle/ai.lua komt het
-- woord "drift" geen enkele keer voor, en scriptai speelt alleen een lijn af met de
-- neus vooruit. Dus stuurt deze regelaar de auto zelf.
--
-- Hoe hij rijdt, zoals Andre het uitlegde (hij rijdt dit zelf):
--   * Driften is meer gas dan stuur. Het gas bepaalt de hoek, het stuur volgt alleen.
--   * Aanzetten met een clutch kick, niet met de handrem.
--   * De handrem is om een drift te rekken, of om hem in paniek snel rond te krijgen.
--   * Voor een overgang een stukje van het gas, en er weer op zodra de achterkant
--     een eindje is omgekomen.
--
-- Mijlpalen: eerst een cirkel op een vaste straal, daarna een acht.
--
-- Laden en starten (game-engine of MCP):
--   vehicle:queueLuaCommand("extensions.load('pitcrewDriftAi')")
--   vehicle:queueLuaCommand("pitcrewDriftAi.startCircleHere(25, 1)")
--   vehicle:queueLuaCommand("pitcrewDriftAi.stop()")
--
-- Dit stuurt alleen deze ene auto aan, via dezelfde ingang als de AI van het spel
-- (input.event met FILTER_AI). Het raakt niets aan de speler of aan de sessie.

local M = {}

-- ─── instellingen om mee te spelen ──────────────────────────────────────────
local cfg = {
  slipTargetDeg = 40,     -- hoe dwars hij moet staan
  -- De opgegeven straal is waar de cirkel ongeveer ligt, geen eis. Bij een vaste
  -- drifthoek hoort bij elke snelheid een straal; de 200BX op pro_drift_M gaat stabiel
  -- rond op zo'n 17 m bij 45 km/h, ook als je om 25 vraagt.
  --
  -- Dat verschil is geen fout maar precies wat hem stabiel houdt: een drift loopt
  -- vanzelf naar binnen, en de correctie naar de (grotere) doelstraal is wat daar
  -- tegenin duwt. Geprobeerd om de doelstraal naar de werkelijke te laten toelopen -
  -- dan valt die tegendruk weg en spiraalt hij rustig naar binnen, 25 -> 15 -> 11 ->
  -- 7,8 m. Dus: vraag gerust een ruimere cirkel dan hij haalt.
  -- Deze snelheid hoort bij de straal: de straal van een drift volgt uit de snelheid
  -- (ruwweg met het kwadraat), niet uit het stuur. Op 50 km/h liep dezelfde cirkel 36
  -- meter, op 41 zo'n 26 - en een acht van twee keer 36 meter past niet op de baan.
  speed = 41,
  -- Harde bovengrens, los van het doel hierboven. `speed` is een streven waar de
  -- gasregeling omheen werkt en dat ze bij een hoekfout rustig voorbijloopt; dit is een
  -- muur. Zonder dit reed hij een krappe baan op 46 km/h terwijl er 30 in past.
  maxSpeedKmh = 200,
  radiusGain = 0.8,       -- hoe hard hij de gewenste richting naar de straal toe kantelt
  -- De straal houd je vooral met de hoek vast, niet met het stuur: loopt hij naar
  -- binnen, dan iets rechter zetten zodat hij wijder loopt, en andersom. Dit is hoeveel
  -- de doelhoek meebeweegt met de straalfout.
  radiusAngleGain = 0.5,
  slipTargetMin = 15,
  slipTargetMax = 50,
  -- Hoeveel hoek er bij een snelheid uberhaupt in past. Liep de straal uit de hand,
  -- dan vroeg de straalcorrectie om 48 graden terwijl hij nog maar 30 km/h liep - en
  -- dat is geen drift meer maar een spin. Dus het doel loopt mee met de snelheid.
  slipPerKmh = 0.6,
  -- Zoveel over de doelhoek heen en we stoppen met de lijn: dan eerst redden.
  catchMargin = 20,
  catchSteerDeg = 45,     -- bij zoveel slip staat het tegenstuur helemaal open
  wrongWayDeg = 15,       -- zoveel hoek naar de verkeerde kant is ook redden

  -- Rustiger aanzetten: een korte tik is genoeg, en te hard erin gooien geeft juist
  -- dat heen-en-weer waar hij niet uit komt.

  -- Gas: dit doet het eigenlijke werk.
  baseThrottle = 0.35,    -- waar hij omheen regelt
  minDriftThrottle = 0.15, -- nooit helemaal van het gas: dan valt de drift stil
  slipGain = 0.9,         -- gas per eenheid hoekfout (fout gedeeld door de doelhoek)
  speedGain = 0.03,       -- gas per km/h snelheidsfout
  -- Niet op de hoek wachten maar op hoe hard hij loopt: komt de kont snel om, dan nu
  -- al een beetje lossen, ook al klopt de hoek zelf nog. Dat is het pompen met het
  -- gaspedaal dat een mens doet. Zonder dit slingert hij van 0 naar 70 graden en weer
  -- terug, want de hoekfout is pas groot als het al te laat is.
  -- In rustig rondrijden is de hoeksnelheid maar een paar graden per seconde, dus dit
  -- doet daar bijna niets; het bijt pas bij de 20 a 30 graden per seconde van een
  -- overgang. Precies waar het moet.
  slipRateGain = 0.025,   -- gas per graad per seconde
  -- Links remmen, zoals Andre het uitlegde: gas erop houden en er een beetje rem bij.
  -- Dat haalt er snelheid uit zonder de drift te laten vallen - van het gas gaan doet
  -- dat wel - en omdat er meer remdruk naar voren gaat, zet het de auto juist verder
  -- dwars. Precies wat er na een overgang nodig is: daar kwam hij er 10 km/h te hard
  -- uit met te weinig hoek, en dat is waar de acht steeds op strandde.
  -- Met het stuur eruit is de rem het enige dat de snelheid nog tegenhoudt, en de
  -- snelheid is wat de straal bepaalt: op 58 km/h liep hij een cirkel van 36 meter
  -- waar 25 gevraagd was, kaarsrecht en stabiel, maar veel te wijd. Dus mag de
  -- linkervoet flink wat meer doen dan eerst.
  leftFootFrom = 6,       -- vanaf zoveel km/h te hard, en pas als het gas al op is
  leftFootGain = 0.05,    -- rem per km/h te hard
  -- En nooit zoveel dat de voorwielen blokkeren: dan stuurt er niets meer. Op een
  -- zware auto met raceremmen is dat eerder dan je denkt.
  maxLeftFoot = 0.35,
  -- Links remmen is doseren, geen noodstop met het gas erop. Samen mogen de twee
  -- pedalen niet verder komen dan dit, anders staan de voorwielen stil en stuurt er
  -- niets meer. Gemeten op de Grand Marshal: 0,90 gas én 0,70 rem, hoek precies nul,
  -- en een straal die rechtlijnig opliep van 22 naar 169 meter - het stuur stond vol
  -- open en deed niets, want geblokkeerde voorwielen sturen niet.
  pedalBudget = 1.05,
  -- Door een overgang heen mag hij langzamer dan op een lopende cirkel: daar moet de
  -- hoek vanuit bijna recht weer opgebouwd worden, en dat lukt niet op 59 km/h. Dit is
  -- waar de linkervoet zijn werk doet - snelheid eruit, hoek erin, gas blijft staan.

  -- Zakt de motor door, dan een clutch kick midden in de drift: koppeling in, gas
  -- erop, en weer los. De toeren lopen op en de achterwielen laten weer los. Zonder
  -- dit liep hij in de derde bij 30 km/h vast op 1900 toeren en was de drift voorbij.
  bogRpm = 2300,
  blipAboveKmh = 25,      -- stilstaand heeft een kick geen zin
  blipTime = 0.15,
  blipCooldown = 1.5,

  -- In de derde is vol gas nooit nodig. Dit plafond houdt er ruimte over om mee bij te
  -- sturen; stond hij eenmaal op 1,0, dan was de enige correctie die overbleef het
  -- stuur. Precies waarom de tweede versnelling niet werkte.
  maxDriftThrottle = 0.75,

  -- Stuur: dat volgt de slide, en verder niets. Het tegensturen loopt gewoon mee met
  -- de drifthoek, zoals het wiel dat uit zichzelf doet als je het loslaat.
  --
  -- Andre wees erop dat een acht met alleen de pedalen moet kunnen: het stuur is voor
  -- het aanzetten, daarna niet meer. Met een zware correctie op de koersfout (1,2)
  -- stuurde de regelaar de voorwielen naar de lijn toe, en die schuren dan alleen maar
  -- weg - understuur. Gemeten: de straal liep uit van 30 naar 38, 46 en 51 meter
  -- terwijl de hoek keurig bleef staan. Hij ging rechtdoor mét hoek.
  --
  -- De lijn hoort van het gas te komen: loopt hij wijd, dan vraagt de straalcorrectie
  -- om meer hoek (radiusAngleGain) en dat regelt het gaspedaal. Het stuur houdt zich
  -- erbuiten. Vandaar een kleine koersterm, net genoeg om te richten.
  counterGain = 1.0,      -- tegensturen, evenredig met de drifthoek
  headingGain = 0.3,      -- op de koersfout, tijdens de drift zelf
  -- Behalve bij het aanzetten en bij een overgang: daar is het stuur juist wel het
  -- gereedschap. Met alleen de kleine koersterm kwam de kont bij een overgang niet
  -- meer om - hij trok recht, wachtte de overgang uit en moest opnieuw aangezet
  -- worden. Sturen om te beginnen, pedalen om vol te houden.
  initSteerGain = 1.2,
  -- En als de hoek helemaal weg is, telt hetzelfde. Het tegensturen loopt mee met de
  -- drifthoek, dus bij hoek nul stuurt er niets meer - en dan rijdt hij gewoon rechtuit
  -- weg. Gemeten op de Grand Marshal: hoek 0, vol gas, vol rem, en een straal die
  -- oploopt van 19 naar 34, 63, 96 en 130 meter tot hij ergens tegenaan stond.
  -- Pedalen kunnen een auto die recht vooruit rijdt niet terugbrengen; daar is het
  -- stuur voor. Onder countSlipDeg loopt de richtterm dus op naar initSteerGain.
  lostSteerFrom = 12,
  -- ... maar alleen als de lijn ook echt weg is. Te weinig hoek alleen is geen
  -- verloren drift, dat is een drift die weer opgebouwd moet worden - en daar is het
  -- gas juist voor. Met alleen de hoek als maatstaf ontstond een patstelling: weinig
  -- hoek gaf een gasplafond, dat plafond gaf te weinig hoek, en zo bleef hij in een
  -- scheve schuiver van 5 graden hangen.
  lostRadiusFactor = 1.6,
  yawGain = 0.4,          -- demping op de gierhoeksnelheid
  maxSteer = 1.0,

  -- Versnelling. Een handgeschakelde auto staat na een reset in zijn vrij, en dan
  -- loeit hij alleen maar. Wij kiezen dus zelf, in twee stappen omhoog.
  --
  -- De derde, niet de tweede. In de tweede zat de regelaar tegen de begrenzer aan en
  -- was er geen gas meer over om de hoek mee bij te stellen: elke correctie moest van
  -- het stuur komen. Andre rijdt de cirkel in de derde, juist omdat je daar met het
  -- gaspedaal kunt pompen - dat is waar de hoek van hoort te komen.
  shiftUpKmh = 25,        -- de eerste tot hier
  shiftMidKmh = 38,       -- daarna de tweede, tot hier
  driveGear = 3,          -- en daarin driften
  -- Eenmaal dwars blijft hij in die versnelling staan. Op snelheid terugschakelen gaf
  -- een bak die heen en weer sprong (3 - 2 - vrij - 3) precies terwijl de hoek
  -- vastgehouden moest worden, en in zijn vrij doet het gaspedaal helemaal niets.
  -- Maar wel met een uitweg naar beneden. Op een halve cirkel te veel hoek loopt de
  -- snelheid terug, en bij 30 km/h staat de derde op 1900 toeren: daar komt niets
  -- meer uit en zakt hij door naar 11 km/h. Dus een terug om hem op te vangen, en pas
  -- weer omhoog als hij het echt heeft. Die twee grenzen liggen ver uit elkaar, want
  -- vlak bij elkaar geeft dat de springende bak van hiervoor.
  dropGearKmh = 28,       -- hieronder een terug
  -- En op tijd weer terug omhoog. Met 45 km/h kwam hij er niet meer uit: een drift
  -- loopt op 33 tot 43, dus hij bleef in de tweede tegen de begrenzer aan hangen op
  -- 6500 toeren - en daar doet het gaspedaal niets meer. Precies het gat zonder
  -- speling waar de tweede versnelling gisteren op stukliep.
  regainGearKmh = 38,     -- hierboven weer de driftversnelling
  upshiftRpm = 5800,      -- of gewoon: als de toeren op zijn, is die versnelling klaar
  holdGearAboveKmh = 22,  -- daaronder helemaal terug, anders slaat hij af
  -- En in een echt trage bocht de eerste. Op een baan met een haarspeld heeft de
  -- tweede daar niets meer te bieden.
  firstGearBelowKmh = 15,
  shiftCooldown = 0.8,    -- zo lang niets vragen na een schakelverzoek

  -- Aanzetten met een clutch kick.
  entrySpeed = 40,        -- eerst hierheen versnellen
  -- Vol gas vanuit stilstand laat een driftauto alleen maar de banden roken: 6500
  -- toeren in de eerste en 2 km/h. Dus rustig weg en pas vol gas als hij rolt.
  launchThrottle = 0.45,
  launchFullKmh = 20,
  -- Bij volgen: verder dan dit maal de straal en hij rijdt eerst naartoe.
  -- Naderen doet hij rustig: hoe dichterbij, hoe langzamer. Zo komt hij netjes naast
  -- je uit in plaats van er op volle snelheid langs te schieten.
  approachBand = 0.35,      -- zo dicht bij de cirkel is dichtbij genoeg (maal straal)
  approachSteer = 1.2,
  approachLeadDeg = 60,     -- zoveel graden vooruit op de cirkel mikt hij
  -- Volgen is achter hem aan rijden, niet op hem af. Het mikpunt ligt dit aantal
  -- meter achter hem, langs zijn eigen rijrichting; daar gaan we naartoe, op zijn
  -- tempo. Recht op zijn positie af rijden met alles wat je hebt eindigt in een
  -- aanrijding - dat is precies wat er gebeurde.
  followBehind = 16,
  -- Nooit dichter bij hem dan dit. Daarbinnen gaat het gas eruit en remt hij.
  minGap = 9,
  -- Hoe hard hij zijn tempo bijstelt om het gat te sluiten (km/h per meter fout),
  -- en hoeveel hij daarmee van zijn snelheid mag afwijken.
  paceGain = 0.8,
  paceSwing = 22,
  approachSpeedPerMetre = 1.1,
  approachSpeedMin = 18,
  approachSpeedMax = 110,  -- genoeg om een auto van 70+ in te halen
  kickSpeedMin = 20,        -- pas aanzetten binnen dit snelheidsvenster
  kickSpeedMax = 70,
  catchUpMargin = 25,       -- zoveel km/h harder dan hij, om hem in te halen

  -- Rondom kijken. De koppeling voor de telemetrie meet de omgeving al zo; de regelaar
  -- deed dat niet en keek alleen recht vooruit, en dan alleen tijdens het aanrijden.
  -- Daardoor reed hij tijdens een drift gewoon een container in die hij "gezien" had.
  scanRays = 16,
  scanRange = 90,
  -- En vooral: in een drift glijdt hij niet heen waar zijn neus wijst. Deze kijkt langs
  -- de snelheidsvector - dat is de muur waar hij echt op af gaat.
  travelSlowFrom = 40,    -- vanaf deze vrije ruimte langs de glijrichting gas eruit
  travelStopFrom = 15,    -- daarbinnen ook op de rem
  travelSpeedPerMetre = 1.5,  -- zoveel km/h per meter vrije ruimte voor je

  -- Midden op de weg blijven. De opgenomen lijn is die van een mens en kan er net
  -- naast liggen, of - erger - een zijweg in snijden; daar liep hij elke ronde vast.
  -- De baan is overal even breed, dus links en rechts meten en het verschil wegsturen
  -- is een betrouwbaarder richtlijn dan de lijn alleen.
  centreRange = 16,       -- zover opzij kijken naar de rand
  centreGain = 0.08,      -- stuurcorrectie per meter scheefheid
  centreMax = 0.35,       -- meer dan dit stuurt hij er niet voor

  -- Doorslippende wielen leveren niets op: dan staat hij te roken en komt hij niet
  -- vooruit. Zodra de aandrijfwielen harder draaien dan de auto rijdt, moet het gas
  -- eruit - juist bij het gewoon rijden, want daar is wielspin puur verlies. In een
  -- drift is het het doel, dus daar geldt dit niet.
  tractionSlip = 0.15,    -- zoveel mogen de wielen voorlopen (deel van de snelheid)
  tractionGain = 2.0,     -- en zo hard gaat het gas eruit als het meer is
  tractionStill = 2.0,    -- bij stilstand: zoveel m/s wielsnelheid is al doorslippen

  -- Muren. Dezelfde stralen als de telemetriekoppeling gebruikt; hiermee rijdt hij
  -- niet meer vol gas een vangrail in.
  wallRange = 14,
  wallSlowFrom = 10,        -- vanaf deze vrije ruimte gaat hij van het gas
  wallSteer = 0.8,
  -- Vastzitten: te weinig ruimte voor zich en te langzaam. Dan achteruit, want gas
  -- geven tegen een muur helpt niet - daar stond hij een keer 25 seconden te duwen.
  stuckClear = 4,
  stuckSpeed = 6,
  stuckAfter = 1.2,         -- zo lang moet dat duren voor hij achteruit gaat
  stallAfter = 2.5,         -- gas erop en toch stil: ook vast, iets later gemeld
  reverseSeconds = 2.0,
  -- Zoveel keer achteruit op een rij en dan is het klaar. Tegen de muur van de baan
  -- bleef hij anders eindeloor heen en weer schuiven: vooruit tot de muur, tweeeneenhalve
  -- seconde achteruit, weer vooruit. Beter gewoon stoppen en het zeggen.
  stuckGiveUp = 3,
  -- Schade in de gaten houden. Een beschadigde auto stuurt en remt slechter, en dan
  -- rijdt hij zichzelf verder kapot: eerst een tik, dan stuurt hij scheef, dan de
  -- volgende tik. Boven deze waarde stopt hij en zegt hij het, in plaats van door te
  -- blijven malen.
  -- Let op de schaal: beamstate.damage is NIET hetzelfde getal als de damageSum die
  -- de MCP-koppeling geeft. Gemeten op dezelfde auto: beamstate 19.712 tegen damageSum
  -- 64.431.148, ruwweg een factor drieduizend. Een drempel van 200.000 op beamstate
  -- gaat dus nooit af, ook niet bij een wrak.
  maxDamage = 3000,
  -- Raakt hij je kwijt (verder dan dit maal de straal), dan rijdt hij eerst weer
  -- naar je toe in plaats van in de verte een cirkel te blijven najagen.
  reapproachFactor = 2.5,
  -- Hoeveel gas er bij een kick op gaat. Stond op vol, en dat is meer dan iemand die
  -- deze baan rijdt ooit gebruikt: gemeten over 1257 metingen komt hij geen enkele keer
  -- boven 0,9, met een mediaan van 0,33. Vol gas in een krappe eerste bocht gooit hem
  -- gewoon rond.
  kickThrottle = 0.6,
  kickClutchTime = 0.12,  -- zo lang de koppeling in, dan loslaten: dat is de kick
  kickSteer = 0.5,        -- hoeveel hij erbij instuurt
  kickTimeout = 1.5,      -- levert de kick niets op, dan de handrem als noodgreep
  panicBrakeTime = 0.5,

  -- Rechtgetrokken: pas opnieuw aanzetten als dat echt even duurt. Een halve seconde
  -- weinig hoek is gewoon een correctie, geen reden voor een nieuwe clutch kick.
  straightSeconds = 0.8,

  -- Achter iemand aan meerijden om een lijn te leren kennen. Geen drift, geen kick,
  -- en vooral: geen jaagmodus. De ingebouwde 'chase' van het spel is gemaakt om een
  -- auto te pákken, en dat deed hij ook - vol op de achterkant van de speler.
  trailGap = 7.5,         -- hart op hart; twee Barstows van 5,3 m staan dan ~2 m uit elkaar
  trailGain = 2.0,        -- km/h per meter dat het gat te groot is
  trailMaxKmh = 50,       -- harder gaat hij niet, wat de ander ook doet
  trailMaxThrottle = 0.6,
  trailMinRollKmh = 12,   -- zolang het gat groot is niet onder dit tempo blijven hangen
  trailPanicGap = 6,      -- daarbinnen alleen nog remmen
  -- Tijdens het volgen een veel kortere noodafstand dan tijdens een drift. Met de
  -- driftwaarde (15 m) remde hij op een smalle baan continu: boven 8 km/h rem, eronder
  -- gas, en zo bleef hij precies op 8 km/h hangen terwijl het gat naar 90 m groeide.
  trailStopFrom = 4,
  trailCrumbStep = 3,     -- om de zoveel meter een broodkruimel op zijn lijn
  trailCrumbReach = 5,    -- zo dicht erbij telt hij als gehad
  -- Hoe hard mag hij hier eigenlijk? Dat volgt uit de bocht die in de kruimels zit,
  -- niet uit hoe ver hij achterligt. Zonder dit vroeg een gat van tachtig meter
  -- gewoon om vijftig km/h, ook als er een haarspeld in zat - en dan ligt hij in de
  -- muur in plaats van achter je.
  trailLookAhead = 25,    -- zoveel meter kruimels vooruit kijken
  trailLatAccel = 7,      -- zijwaartse versnelling die we hem toestaan (m/s2)

  -- Route: een reeks punten dwars langs rijden, voor een echte baan in plaats van een
  -- figuur op een vlakte. De driftrichting volgt uit de bocht die er aankomt.
  -- Met 18 m telde een punt al als gehaald terwijl de weg maar zeven meter breed is:
  -- dwars over het gras afsnijden vinkte de punten net zo hard af. Een ronde was dan
  -- geen ronde. Nu strakker, én met een controle of hij wel op de weg reed.
  routeReach = 8,         -- zo dicht bij een punt telt het als gehaald
  -- Waar hij op mikt ligt verderop dan het eerstvolgende punt. Mikken op een punt dat
  -- op 8 meter ligt is bij 46 km/h nog geen seconde vooruit; dan stuurt hij van punt
  -- naar punt in plaats van een lijn te rijden. Dit is de afstand waarop hij mikt,
  -- langs de route gemeten.
  routeAimAhead = 18,
  routeWidth = 5,         -- zoveel meter naast de hartlijn heet nog op de weg
  routeOnRoadPart = 0.9,  -- zoveel van de ronde moet dat zo zijn, anders telt hij niet
  routeRadius = 30,       -- nominale bochtstraal, voor de demping op het gieren
  routeFlipDeg = 15,      -- vanaf zoveel bochtverandering de andere kant op
  -- En kijk daarbij een punt of twee vooruit. Pas omdraaien als de bocht er al is,
  -- betekent op een baan dat je hem al in zit: bij 44 km/h duurde een overgang 2,4 s
  -- en dat is 29 meter, op een weg van zeven meter breed.
  -- Vooruitkijken naar een bocht de andere kant op. Op 2 gezet pakte hij de grootste
  -- hoek uit drie opeenvolgende stukjes, en op een met de hand gereden lijn zit daar
  -- genoeg gewiebel in om steeds een tegenbocht te "zien": hij draaide zich suf en
  -- kwam aan driften niet meer toe (hoek mediaan 2 graden). 0 = alleen naar de bocht
  -- kijken waar hij nu heen rijdt.
  routeFlipLead = 0,
  -- Ligt hij verder dan dit naast de lijn, dan is de drift niet meer te redden: eerst
  -- gewoon terugrijden naar de lijn, dan pas weer aanzetten. Zonder dit reed hij na
  -- één mislukte overgang de rest van de ronde dwars over het middenterrein, en bleef
  -- de teller vrolijk punten afvinken die hij toevallig passeerde.
  -- Ruim nemen. Op 15 m sloeg dit aan bij elke normale driftuitloop, en omdat "kwijt"
  -- terugvalt op gewoon rijden reed hij daarna de halve baan netjes rechtuit. Het is
  -- bedoeld voor echt kwijt zijn - dwars over het middenterrein - niet voor een bocht
  -- die wat wijd loopt.
  routeLostDist = 28,

  -- Scandinavische flick. Vlak voor een bocht eerst de ándere kant op sturen en dan
  -- hard terug: het gewicht slingert mee en zet de achterkant los, precies op het
  -- moment dat je de bocht in gaat. Dat is hier het gereedschap, want een clutch kick
  -- moet zijn hoek nog opbouwen en daar is op deze baan geen tijd voor - er komt om de
  -- drie tot vier seconden een bocht.
  -- Gemeten: op 25 graden flickt hij ook op elk klein knikje in een met de hand
  -- gereden lijn, en dan verstoort hij de drift meer dan hij hem opzet. Op 35, met een
  -- langere wachttijd, ging het driftaandeel van 26 naar 47 procent.
  -- Over hoeveel meter hij de bocht meet. Twee stukken van deze lengte: de koers van
  -- het eerste tegen die van het tweede. Bij 12 meter geeft een bocht van 25 meter
  -- straal zo'n 27 graden, een bocht van 15 meter zo'n 45.
  cornerLookM = 12,
  flickFromDeg = 35,      -- vanaf zoveel bocht vooruit is het de moeite
  flickTime = 0.45,       -- zo lang de verkeerde kant op
  flickSteer = 0.75,      -- en zo ver
  flickBrake = 0.3,       -- met wat rem erbij: gewicht naar voren, kont licht
  flickThrottle = 0.15,   -- gas eraf tijdens het uitzetten
  flickCooldown = 4,      -- niet twee flicks achter elkaar
  flickMaxSlip = 12,      -- alleen als hij nog recht staat
  flickBeforeM = 20,      -- zoveel meter voor de bocht begint hij eraan
  -- Bij een echt krappe bocht is een flick alleen niet genoeg: dan gaat de handrem er
  -- even bij om hem rond te trekken, zoals Andre hem gebruikt. Alleen bij het aanzetten
  -- van zo'n bocht, niet als redmiddel.
  handbrakeFromDeg = 42,  -- vanaf zo'n bocht de handrem erbij
  handbrakeTime = 0.35,
  -- Net als bij het volgen: hoe hard hij hier mag, volgt uit de bocht die eraan komt.
  -- Zonder dit betekent "iets harder" gewoon "wijder", tot hij naast de baan ligt.
  routeLookAhead = 30,    -- zoveel meter route vooruit kijken
  routeLatAccel = 7,      -- zijwaarts wat de banden aankunnen (m/s2), rijdend
  -- Tijdens het driften géén snelheidsbegrenzer op de bocht. Geprobeerd, en het
  -- werkt averechts: hij remt zich zo ver terug dat er geen drift meer in zit. Met een
  -- korte horizon werd de hoek mediaan 1 graad en bleef hij 0% van de ronde boven de
  -- vijftien - keurig op de weg, maar rijdend, niet driftend. Een auto die dwars staat
  -- remt zichzelf al af; dat is de begrenzer. 0 = uit.
  routeDriftLatAccel = 0,

  -- Acht: omdraaien op het kruispunt, niet na een afgesproken aantal graden. Op de
  -- hoek afgaan gaf de wissel op een willekeurige plek in het rondje, en dan begint het
  -- volgende rondje vijfenveertig meter van zijn eigen middelpunt - daar komt hij nooit
  -- meer netjes omheen. Het kruispunt is waar hij aanzette; daar komt hij elk rondje
  -- vanzelf weer langs.
  eightMinSweep = 200,      -- eerst een eind rond, anders wisselt hij meteen weer
  eightCrossRadius = 12,    -- zo dicht bij het kruispunt heet het langskomen
  eightMaxSweep = 400,      -- komt hij er niet langs, dan toch maar omdraaien

  -- Wanneer een rondje meetelt. Rondrijden is geen driften: toen het gasplafond
  -- vastzat op een kwart reed hij keurig cirkels op 3 graden hoek, en de teller
  -- telde die vrolijk mee. Een rondje telt dus alleen als hij er het grootste deel
  -- van echt dwars in stond.
  countSlipDeg = 12,        -- vanaf hier heet het driften
  countDriftPart = 0.7,     -- zoveel van het rondje moet dat zo zijn

  -- Het begin van een overgang: in één keer van het gas af, met een tik op de rem
  -- erbij. Niet netjes terugregelen naar een kwart - hoe abrupter het gas eraf gaat,
  -- hoe sneller de kont omkomt. Het gewicht gaat naar voren, de achterkant wordt licht
  -- en draait mee. Daarna pas weer gas.
  snapTime = 0.3,         -- zo lang helemaal van het gas
  snapBrake = 0.45,       -- en zoveel rem erbij
  -- En meteen daarna een clutch kick. Het gewicht is dan net naar voren gegaan en de
  -- achterkant is licht; de schok van de koppeling zet hem dan om. Bij een lichte auto
  -- kan het zonder, bij een zware niet: de Grand Marshal (twee ton, 305 banden) bleef
  -- na elke overgang seconden op hoek nul hangen. De kick tegen een doorzakkende motor
  -- helpt daar niet, want in de tweede staat hij dan op 5600 toeren. Op 0 zetten om
  -- hem uit te schakelen.
  transitionKick = 0.15,

  -- Overgang: eerst abrupt van het gas, dan er vol op. Niet een beetje — de
  -- achterwielen mogen onderweg naar de andere kant geen grip terugkrijgen. Met een
  -- kwart gas hapert de overgang: de kont komt half om, de banden pakken weer, en hij
  -- staat er recht in. Dat was de zwakke plek in de hele beweging: te laat op het gas
  -- en te weinig.
  transitionThrottle = 1.0,
  -- Na een overgang komt de hoek uit de gewichtsoverdracht, niet uit het gaspedaal.
  -- De regeling zag daar slip 0 tegen een doel van 35 en gaf meteen driekwart gas -
  -- en dan schiet hij er aan de andere kant doorheen (64, 68 graden). Dus het gas in
  -- deze tijd rustig laten oplopen naar het gewone plafond.
  -- Zo lang na een overgang geldt hij niet als rechtgetrokken: door de nul gaan hoort
  -- bij een overgang.
  settleSeconds = 3.0,
  -- Een hoek die nog aan het opbouwen is, is geen rechtgetrokken auto. Een zware auto
  -- heeft na een overgang een paar seconden nodig voor de hoek er weer in zit; zonder
  -- deze uitzondering zette de regeling midden in dat opbouwen opnieuw aan. De acht
  -- reed gewoon door, maar de telling begon elk rondje opnieuw.
  buildingRate = 3,       -- graden per seconde de goede kant op
  settleSlowKmh = 3,      -- zoveel langzamer mikken tijdens en net na een overgang
  transitionExitSlipDeg = 10,
  -- Kort. Op een vlakte mag een overgang rustig twee seconden duren; op een baan met
  -- bochten om de tien meter is hij dan allang naast de weg.
  transitionTimeout = 1.5,
}

-- Tekens. Het stuurteken volgt uit wat we al wisten: in BeamNG is een positieve
-- stuurinvoer naar rechts (nagekeken in brakedDifferentialSteering.lua), terwijl de
-- koersfout hieronder positief is als hij naar links moet. Vandaar -1.
-- Het teken van de gierhoeksnelheid is in het spel gemeten (18-09-2026, 200BX): bij
-- linksom sturen meldde obj:getYawAngularVelocity() consequent -0,4 tot -0,6. Wij
-- rekenen linksom positief, dus -1. Met +1 telde de demping bij de draaiing op in
-- plaats van ertegenin, en spinde hij gegarandeerd.
local SIGN_STEER = -1
local SIGN_YAW = -1

-- Wie hij volgt. Is dit gezet, dan schuift het middelpunt van de cirkel elke frame
-- mee met die auto: hij drift dan om jou heen in plaats van om een vast punt.
local followId = nil

local state = 'off' -- off | launch | kick | drift | transition
-- Rondjes tellen. Zonder dit is "vijf rondjes gehaald" een kwestie van kijken en
-- hopen; met de opgetelde hoek om het middelpunt is het te meten. Alleen aaneengesloten
-- rondjes tellen: valt de drift eruit, dan begint de telling opnieuw (zie setPhase).
-- Acht, tellers en de oefening: elk in één tabel. Lua staat een functie maar 60
-- upvalues toe, en update() raakt ze allemaal aan; losse locals kosten er elk één.
local eg = { on = false, set = false, a = { x = 0, y = 0 }, b = { x = 0, y = 0 },
             cross = { x = 0, y = 0 }, onB = false }
local lap = { sweep = 0, theta = nil, loops = 0, eights = 0, time = 0, drift = 0 }
local st = { after = 0, radius = 0, speed = 0, gear = 0, done = false }
-- De twee middelpunten van de acht, en bij welke hij nu hoort.
--
-- Die liggen vast zodra hij aanzet. Eerst legde elke wissel het nieuwe middelpunt
-- gewoon naast de auto neer; dan klopt de figuur wel, maar hij schuift met elke wissel
-- een stuk op. Na vier rondjes stond hij daardoor aan de rand van de baan - drie keer
-- achter elkaar, steeds op hetzelfde punt in de acht. Met twee vaste punten blijft de
-- acht liggen waar hij ligt en trekt de straalcorrectie hem er telkens weer naartoe.
-- Oefening in twee stappen: eerst een aantal rondjes in een lagere versnelling op een
-- krappe cirkel, daarna een versnelling hoger op een ruimere. De teller loopt door: het
-- omschakelen hoort bij de oefening, het is geen nieuwe start.

-- De route: losse lijsten x en y, want een tabel met paren heen en weer sturen door de
-- MCP-brug is nodeloos omslachtig.
-- Alles van de route in één tabel. Lua staat een functie maar 60 upvalues toe en
-- update() zat daar tegenaan; losse locals kosten er elk één, een tabel maar één.
local rt = { on = false, x = {}, y = {}, n = 0, at = 1, laps = 0, loop = true,
             cruise = false, time = 0, onroad = 0, worst = 0, off = 0, lost = false }
-- Volgen doen we op zijn spoor, niet op zijn positie. Recht op de auto voor je af
-- mikken snijdt elke bocht af: op een smalle baan rijd je daarmee de buitenkant in.
-- Dus leggen we broodkruimels langs zijn lijn en rijden we die na.
local tr = { id = nil, gap = 7.5, bx = {}, by = {}, head = 1, tail = 0 }
-- De flick: tot wanneer, welke kant op, en wanneer de vorige was.
local fl = { until_ = 0, dir = 0, last = -10 }

local centre = { x = 0, y = 0 }
local radius = 25
local direction = 1 -- 1 = linksom, -1 = rechtsom
local nextDirection = 1
local timer = 0
local phaseTimer = 0
local panicUsed = false
local pullUntil = 0
local kickUntil = 0     -- koppeling in en gas erop: de clutch kick midden in de drift
local lastBlip = -10
local stuckTimer = 0
local stuckCount = 0
local reverseUntil = 0
local straightTimer = 0
local snapUntil = 0     -- tot wanneer het gas er bij een overgang helemaal af is
local settleUntil = 0   -- tot wanneer het gas na een overgang nog wordt ingehouden
-- Meetschrift: elke tiende seconde een regel, in de auto zelf. Statusvragen over MCP
-- halen hooguit een paar metingen per seconde; om te zien waar op de ronde de drift
-- eruit valt is dat veel te grof.
local trace = { on = false, n = 0, t = 0, rows = {} }

local schade = 0        -- hoe stuk hij is; boven cfg.maxDamage stopt hij
local grip, opBaan, ondergrond = 1, 1, nil   -- wat er onder de banden zit
local lastBrake = 0     -- wat de linkervoet deed, alleen om te laten zien
local lastGas = 0       -- en wat het gaspedaal deed: nodig om vastzitten te merken
local slipRate = 0      -- hoe hard de drifthoek loopt, graden per seconde (gladgestreken)
local lastSlip = 0
local lastShift = -10
local lastDebug = 0

-- ─── hulpjes ────────────────────────────────────────────────────────────────

local function clamp(v, lo, hi)
  if v < lo then return lo elseif v > hi then return hi else return v end
end

--- Afstand van een punt tot het lijnstuk AB. Zo weten we hoe ver hij naast de
--- hartlijn van de weg rijdt, en niet alleen hoe dicht hij bij een punt is.
local function distToSegment(px, py, ax, ay, bx, by)
  local dx, dy = bx - ax, by - ay
  local len2 = dx * dx + dy * dy
  local t = 0
  if len2 > 0.0001 then
    t = ((px - ax) * dx + (py - ay) * dy) / len2
    if t < 0 then t = 0 elseif t > 1 then t = 1 end
  end
  local qx, qy = ax + dx * t, ay + dy * t
  return math.sqrt((px - qx) ^ 2 + (py - qy) ^ 2)
end

-- Waar de banden op staan. De wielen melden per stuk het materiaal onder zich
-- (contactMaterialID1); particles.getMaterialsParticlesTable() geeft de namen erbij.
-- Beton bestaat niet als eigen soort - dat meldt zich als asfalt of rots.
local SURF = {
  naam = { [10] = 'asfalt', [11] = 'nat asfalt', [12] = 'glad', [13] = 'rots',
           [14] = 'stof', [15] = 'aarde', [16] = 'zand', [17] = 'zandweg',
           [18] = 'modder', [19] = 'grind', [20] = 'gras', [21] = 'ijs',
           [22] = 'sneeuw', [29] = 'kerb', [30] = 'kinderkopjes' },
  -- Hoeveel grip er ongeveer is, als deel van asfalt.
  grip = { [10] = 1.0, [30] = 0.95, [13] = 0.9, [29] = 0.85, [11] = 0.7,
           [12] = 0.4, [19] = 0.55, [17] = 0.5, [14] = 0.45, [15] = 0.45,
           [16] = 0.4, [18] = 0.35, [20] = 0.45, [21] = 0.2, [22] = 0.3 },
  -- Wat als baan telt. Een kerb hoort erbij; gras en grind niet.
  baan = { [10] = true, [11] = true, [13] = true, [29] = true, [30] = true },
}

--- Gemiddelde grip onder de wielen, welk deel er op de baan staat, en het slechtste
--- materiaal dat er onder zit.
local function readSurface()
  if not (wheels and wheels.wheels) then return 1, 1, nil end
  local n, grip, opBaan, slechtste = 0, 0, 0, nil
  for _, w in pairs(wheels.wheels) do
    local id = w and w.contactMaterialID1
    if id and id >= 0 then
      local g = SURF.grip[id] or 0.6
      n, grip = n + 1, grip + g
      if SURF.baan[id] then opBaan = opBaan + 1 end
      if not slechtste or g < (SURF.grip[slechtste] or 0.6) then slechtste = id end
    end
  end
  if n == 0 then return 1, 1, nil end
  return grip / n, opBaan / n, slechtste
end

--- Hoeveel gas er nog mag, gezien hoe hard de wielen doorslippen. 1 = alles mag.
local function tractionCap(speed)
  local ws = electrics.values.wheelspeed
  if not ws then return 1 end
  local over = ws - speed
  if over <= 0 then return 1 end
  if speed < 1 then
    if over <= cfg.tractionStill then return 1 end
    return clamp(1 - (over - cfg.tractionStill) * 0.3, 0.15, 1)
  end
  local ratio = over / speed
  if ratio <= cfg.tractionSlip then return 1 end
  return clamp(1 - (ratio - cfg.tractionSlip) * cfg.tractionGain, 0.15, 1)
end

local function wrapAngle(a)
  while a > math.pi do a = a - 2 * math.pi end
  while a < -math.pi do a = a + 2 * math.pi end
  return a
end

-- clutch mag nil zijn: dan laten we het koppelingspedaal met rust. Dat moet ook, want
-- een handgeschakelde auto slaat af als wij bij stilstand het pedaal omhoog houden.
local function drive(steering, throttle, brake, handbrake, clutch)
  input.event("steering", clamp(steering, -cfg.maxSteer, cfg.maxSteer), "FILTER_AI", nil, nil, nil, "ai")
  lastGas = clamp(throttle, 0, 1)
  input.event("throttle", lastGas, "FILTER_AI", nil, nil, nil, "ai")
  input.event("brake", clamp(brake, 0, 1), "FILTER_AI", nil, nil, nil, "ai")
  input.event("parkingbrake", clamp(handbrake, 0, 1), "FILTER_AI", nil, nil, nil, "ai")
  if clutch ~= nil then
    input.event("clutch", clamp(clutch, 0, 1), "FILTER_AI", nil, nil, nil, "ai")
  end
end

-- ─── besturing van buitenaf ─────────────────────────────────────────────────

local function setPhase(name)
  state = name
  phaseTimer = 0
  -- Een clutch kick betekent dat de vorige drift eruit lag. De teller gaat dus terug
  -- naar nul: vijf rondjes op een rij zijn vijf rondjes zonder opnieuw aanzetten.
  if name == 'kick' then
    lap.loops, lap.eights, lap.sweep, lap.theta = 0, 0, 0, nil
    lap.time, lap.drift = 0, 0
  end
end

--- Zorgt dat er een versnelling in zit. Zonder dit staat hij in zijn vrij te toeren.
---
--- Met een rem op de herhaling: tijdens het schakelen staat de bak even in zijn vrij,
--- dus elk frame opnieuw vragen ziet steeds "verkeerde versnelling" en houdt hem
--- daarmee eeuwig in neutraal. Eén verzoek, dan even wachten.
local function ensureGear(speedKmh)
  local c = controller.mainController
  if not c or type(c.shiftToGearIndex) ~= 'function' then return end
  if timer < lastShift then lastShift = -10 end
  if timer - lastShift < cfg.shiftCooldown then return end
  local want = 1
  if state == 'launch' then
    if speedKmh > cfg.shiftMidKmh then want = cfg.driveGear
    elseif speedKmh > cfg.shiftUpKmh then want = math.min(2, cfg.driveGear) end
  elseif speedKmh < cfg.holdGearAboveKmh then
    want = speedKmh < cfg.firstGearBelowKmh and 1 or math.min(2, cfg.driveGear)
  else
    -- Tussen de twee grenzen blijft staan wat erin zit.
    want = electrics.values.gearIndex or cfg.driveGear
    if want > cfg.driveGear then
      -- Hoger dan de gevraagde driftversnelling: terug. Dat gebeurt als driveGear
      -- halverwege omlaag gaat - bij afstellen, of als de oefening weer met de tweede
      -- begint na een ronde in de derde. De rem op terugschakelen hieronder kijkt
      -- alleen naar snelheid en liet hem dan gewoon in de derde staan.
      want = cfg.driveGear
    elseif want >= cfg.driveGear and speedKmh < cfg.dropGearKmh then
      want = math.min(2, cfg.driveGear)
    elseif want < cfg.driveGear and (speedKmh > cfg.regainGearKmh
                                     or (electrics.values.rpm or 0) > cfg.upshiftRpm) then
      want = cfg.driveGear
    end
    if want < 1 then want = cfg.driveGear end
  end
  if (electrics.values.gearIndex or 0) ~= want then
    c.shiftToGearIndex(want)
    lastShift = timer
  end
end

--- Alles wat aan de klok van de run hangt, terug naar nul.
---
--- timer begint bij elke run opnieuw op 0, en wie dan nog een "tot wanneer" uit de
--- vorige run laat staan, kijkt een hele run lang naar een toekomst die al geweest is.
--- Twee keer misgegaan, allebei zonder foutmelding: lastShift blokkeerde elk
--- schakelverzoek (de bak bleef in zijn vrij, 6600 toeren, 1 km/h), en settleUntil
--- hield het gasplafond een hele run op het kwart gas van een overgang - de auto reed
--- toen keurig een cirkel op 1500 toeren zonder ook maar te driften.
local function resetClocks()
  lastShift = -10
  lastBlip = -10
  snapUntil = 0
  settleUntil = 0
  kickUntil = 0
  pullUntil = 0
  reverseUntil = 0
  straightTimer = 0
  stuckTimer = 0
  stuckCount = 0
end

local function startCircle(cx, cy, r, dir)
  followId = nil
  tr.id = nil
  rt.on = false
  eg.on = false
  eg.set = false
  st.after, st.done = 0, false
  resetClocks()
  centre.x, centre.y = cx, cy
  radius = math.max(8, r or 25)
  direction = (dir or 1) >= 0 and 1 or -1
  nextDirection = direction
  timer = 0
  panicUsed = false
  pullUntil = 0
  stuckTimer = 0
  reverseUntil = 0
  setPhase('launch')
  log('I', 'pitcrewDriftAi', string.format('cirkel om %.1f,%.1f straal %.0f richting %d',
    cx, cy, radius, direction))
end

--- Legt het middelpunt naast de auto, op de kant waar hij heen gaat draaien.
local function centreBeside()
  local p = obj:getPosition()
  local f = obj:getDirectionVector()
  local flen = math.sqrt(f.x * f.x + f.y * f.y)
  local fx, fy = flen > 0.01 and f.x / flen or 0, flen > 0.01 and f.y / flen or 1
  centre.x = p.x - fy * direction * radius
  centre.y = p.y + fx * direction * radius
end

--- Cirkel naast de auto. Het middelpunt wordt pas echt vastgelegd als de drift begint:
--- tussen het startsein en de eerste slide rijdt hij eerst honderd meter rechtuit, en
--- anders ligt de cirkel daar nog waar hij vertrok.
local function startCircleHere(r, dir)
  radius = math.max(8, r or 25)
  direction = (dir or 1) >= 0 and 1 or -1
  centreBeside()
  startCircle(centre.x, centre.y, radius, direction)
end

--- Rustig achter een andere auto aan, op afstand. Om een lijn te leren kennen.
local function trail(id, gap)
  id = tonumber(id)
  if not id then return end
  tr.id = id
  tr.gap = tonumber(gap) or cfg.trailGap
  tr.bx, tr.by, tr.head, tr.tail = {}, {}, 1, 0
  rt.on, followId, eg.on, eg.set = false, nil, false, false
  st.after, st.done = 0, false
  resetClocks()
  timer = 0
  setPhase('launch')
  log('I', 'pitcrewDriftAi', string.format('volgt %d op %.1f m, rustig', tr.id, tr.gap))
end

--- Hoe hard de route hier toelaat: R = afgelegde lengte gedeeld door de hoek die hij
--- daarin draait, en v = wortel(a * R). Dezelfde rekensom als bij het volgen.
local function routeCornerSpeed(px, py, latAccel)
  if not rt.on or rt.n < 3 then return 1e9 end
  local turn, dist, lastAng = 0, 0, nil
  local cx, cy, i, steps = px, py, rt.at, 0
  while steps < rt.n and dist < cfg.routeLookAhead do
    local dx, dy = rt.x[i] - cx, rt.y[i] - cy
    local seg = math.sqrt(dx * dx + dy * dy)
    if seg > 0.5 then
      local ang = math.atan2(dy, dx)
      if lastAng then turn = turn + math.abs(wrapAngle(ang - lastAng)) end
      lastAng, dist, cx, cy = ang, dist + seg, rt.x[i], rt.y[i]
    end
    i = i % rt.n + 1
    steps = steps + 1
  end
  if turn > 0.05 and dist > 1 then
    return math.sqrt(latAccel * (dist / turn)) * 3.6
  end
  return 1e9
end

--- Een route: een reeks punten die hij dwars langs rijdt.
---
--- `pts` is een vlakke lijst x1,y1,x2,y2,... De driftrichting wordt onderweg bepaald
--- uit de bocht die eraan komt; bij een bocht de andere kant op volgt een overgang.
--- `cruise` = alleen rondrijden, niet driften. Om een lijn te leren kennen.
local function startRoute(pts, loop, cruise)
  rt.x, rt.y, rt.n = {}, {}, 0
  for i = 1, #pts - 1, 2 do
    rt.n = rt.n + 1
    rt.x[rt.n], rt.y[rt.n] = pts[i], pts[i + 1]
  end
  if rt.n < 3 then
    log('E', 'pitcrewDriftAi', 'route heeft minstens drie punten nodig')
    rt.n = 0
    return
  end
  tr.id = nil
  rt.on, rt.loop, rt.laps = true, loop ~= false, 0
  rt.cruise = cruise == true
  rt.lost = false
  -- Richting uit de eerste bocht halen. Zonder dit bleef de richting van de vorige
  -- run staan, en dan begint hij met een overgang die nergens op slaat - en komt hij
  -- aan een flick niet eens toe.
  local b1, b2, b3 = 1, 2, math.min(3, rt.n)
  local bx1, by1 = rt.x[b2] - rt.x[b1], rt.y[b2] - rt.y[b1]
  local bx2, by2 = rt.x[b3] - rt.x[b2], rt.y[b3] - rt.y[b2]
  direction = math.deg(wrapAngle(math.atan2(by2, bx2) - math.atan2(by1, bx1))) >= 0 and 1 or -1
  nextDirection = direction
  rt.time, rt.onroad, rt.worst, rt.off = 0, 0, 0, 0
  -- Bij het dichtstbijzijnde punt beginnen, niet bij het eerste uit de lijst: anders
  -- rijdt hij eerst honderdvijftig meter naar de overkant van de baan.
  local here = obj:getPosition()
  local best, bestD = 1, 1e9
  for i = 1, rt.n do
    local d = (rt.x[i] - here.x) ^ 2 + (rt.y[i] - here.y) ^ 2
    if d < bestD then best, bestD = i, d end
  end
  rt.at = best % rt.n + 1
  followId, eg.on, eg.set = nil, false, false
  st.after, st.done = 0, false
  resetClocks()
  fl.until_, fl.last = 0, -10
  timer = 0
  panicUsed = false
  setPhase('launch')
  log('I', 'pitcrewDriftAi', string.format('route met %d punten, %s', rt.n,
    rt.loop and 'rondgaand' or 'eenmalig'))
end

--- Een acht: dezelfde cirkel, maar na elk rondje de andere kant op.
---
--- Het kruispunt van de acht is steeds waar de auto op dat moment rijdt. Het nieuwe
--- middelpunt legt centreBeside aan zijn andere kant, dus de twee rondjes raken elkaar
--- daar - een acht dus, zonder dat we een vaste lijn hoeven uit te rekenen waar een
--- driftende auto zich toch niet aan houdt.
local function startEightHere(r, dir)
  startCircleHere(r, dir)
  eg.on = true
end

--- Vrije ruimte schuin vooruit, en naar welke kant het ruimer is.
---
--- Dezelfde aanpak als in de telemetriekoppeling: een horizontale straal een halve
--- meter boven het midden van de auto, zodat vlakke grond niet meetelt.
local rayPos, rayDir

--- Eén horizontale straal, een halve meter boven het midden van de auto. Zelfde truc
--- als in de telemetriekoppeling (zie Docs/DRIFT-SCORING.md par. 3): horizontaal en een
--- eindje omhoog, zodat vlakke grond niet meetelt maar een vangrail of een container
--- wel. Geeft de afstand terug, of `len` als er niets is.
local function castFlat(px, py, pz, dx, dy, len)
  if not rayPos then
    local ok = pcall(function() rayPos, rayDir = vec3(0, 0, 0), vec3(0, 0, 0) end)
    if not ok then return len end
  end
  rayPos:set(px, py, pz + 0.5)
  rayDir:set(dx, dy, 0)
  return obj:castRayStatic(rayPos, rayDir, len)
end

--- Rondom kijken: `scanRays` stralen in een cirkel. Geeft de kleinste afstand terug en
--- in welke richting die zit, plus de hele lijst om te laten zien.
local function scanAround(px, py, pz, len)
  local n = math.floor(cfg.scanRays)
  local nearest, nearestDeg, list = len, 0, {}
  for i = 0, n - 1 do
    local a = i * 2 * math.pi / n
    local d = castFlat(px, py, pz, math.cos(a), math.sin(a), len)
    list[i + 1] = d
    if d < nearest then nearest, nearestDeg = d, math.deg(a) end
  end
  return nearest, nearestDeg, list
end

local function lookAhead(px, py, pz, fx, fy)
  if not rayPos then
    local ok = pcall(function() rayPos, rayDir = vec3(0, 0, 0), vec3(0, 0, 0) end)
    if not ok then return cfg.wallRange, 0 end
  end
  local rx, ry = fy, -fx
  local nearest, freeSide = cfg.wallRange, 0
  for _, deg in ipairs({ -35, 0, 35 }) do
    local rad = math.rad(deg)
    local c, sn = math.cos(rad), math.sin(rad)
    rayPos:set(px, py, pz + 0.5)
    rayDir:set(fx * c + rx * sn, fy * c + ry * sn, 0)
    local hit = obj:castRayStatic(rayPos, rayDir, cfg.wallRange)
    if hit < nearest then nearest = hit end
    -- Ruimte links optellen als plus, rechts als min: het teken wijst de vrije kant.
    freeSide = freeSide - deg / 35 * hit
  end
  return nearest, freeSide
end

--- De gevolgde auto, via de lijst die de game-engine van alle voertuigen bijhoudt.
--- Geeft de hele staat terug: we hebben ook zijn snelheid nodig om hem bij te benen.
local function stateOf(id)
  if not (mapmgr and mapmgr.getObjects) then return nil end
  local objects = mapmgr.getObjects()
  if not objects then return nil end
  for key, other in pairs(objects) do
    if tonumber(other.id or key) == id and other.pos then return other end
  end
  return nil
end

local function positionOf(id)
  local other = stateOf(id)
  return other and other.pos or nil
end

--- Snelheid van de gevolgde auto in km/h, of 0.
local function speedOf(id)
  local other = stateOf(id)
  if not (other and other.vel) then return 0 end
  return math.sqrt(other.vel.x * other.vel.x + other.vel.y * other.vel.y) * 3.6
end

--- Het punt waar we heen willen: een stuk achter hem, langs zijn rijrichting.
--- Staat hij stil of weten we zijn richting niet, dan gewoon zijn eigen plek.
local function chasePoint(id)
  local other = stateOf(id)
  if not other or not other.pos then return nil, 0, 0 end
  local dx, dy = 0, 0
  if other.dirVec then
    local len = math.sqrt(other.dirVec.x * other.dirVec.x + other.dirVec.y * other.dirVec.y)
    if len > 0.01 then dx, dy = other.dirVec.x / len, other.dirVec.y / len end
  end
  local speed = 0
  if other.vel then
    speed = math.sqrt(other.vel.x * other.vel.x + other.vel.y * other.vel.y) * 3.6
  end
  return { x = other.pos.x - dx * cfg.followBehind,
           y = other.pos.y - dy * cfg.followBehind }, speed, math.atan2(dy, dx)
end

--- Drift om een andere auto heen in plaats van om een vast punt: het middelpunt van
--- de cirkel schuift elke frame mee. Rijdt die auto weg, dan komt hij vanzelf achter
--- hem aan; staat hij stil, dan draait hij er rondjes omheen.
local function follow(id, r)
  id = tonumber(id)
  if not id then return end
  rt.on = false
  local pos = positionOf(id)
  if not pos then
    log('E', 'pitcrewDriftAi', 'voertuig ' .. tostring(id) .. ' niet gevonden')
    return
  end
  radius = math.max(8, r or 20)
  eg.on = false
  resetClocks()
  direction = 1
  nextDirection = 1
  timer = 0
  panicUsed = false
  pullUntil = 0
  centre.x, centre.y = pos.x, pos.y
  followId = id
  stuckTimer = 0
  reverseUntil = 0
  setPhase('launch')
  log('I', 'pitcrewDriftAi', string.format('volgt voertuig %d op %.0f m', id, radius))
end

--- De andere kant op: van het gas, en er weer op zodra de kont om is. Voor de acht.
local function beginTransition(newDirection, newCentreX, newCentreY)
  if state == 'off' then return end
  nextDirection = (newDirection or -direction) >= 0 and 1 or -1
  -- De nieuwe cirkel meteen aan de andere kant van de auto leggen. Deden we dat pas
  -- als de overgang klaar was, dan stuurde hij de hele overgang lang naar de verkeerde
  -- kant van de oude cirkel - en daar kwam hij niet meer uit.
  direction = nextDirection
  if newCentreX and newCentreY then
    centre.x, centre.y = newCentreX, newCentreY
  elseif eg.on and eg.set then
    -- Heen en weer tussen de twee vaste middelpunten: dat is de acht.
    eg.onB = not eg.onB
    centre.x = eg.onB and eg.b.x or eg.a.x
    centre.y = eg.onB and eg.b.y or eg.a.y
  else
    centreBeside()
  end
  setPhase('transition')
  snapUntil = timer + cfg.snapTime
  if cfg.transitionKick > 0 then
    -- Vlak na het gas wegnemen, niet tegelijk: eerst het gewicht, dan de schok.
    kickUntil = snapUntil + cfg.transitionKick
    lastBlip = timer
  end
end

--- Handrem, zoals Andre hem gebruikt: om een drift te rekken of hem rond te trekken.
local function pull(seconds)
  pullUntil = timer + (seconds or 0.4)
end

--- Een clutch kick zonder de drift af te breken, om hem te redden als de motor
--- doorzakt. De echte kick-fase begint opnieuw met aanzetten; dit is alleen even de
--- koppeling in en het gas erop, midden in de bocht.
local function blip(seconds)
  kickUntil = timer + (seconds or 0.15)
  lastBlip = timer
end

local function stop()
  state = 'off'
  rt.on = false
  tr.id = nil
  drive(0, 0, 0, 0, 0)
  log('I', 'pitcrewDriftAi', 'gestopt')
end

--- Armeert de tweede stap van de oefening. Aanroepen NA het starten: het starten zet
--- hem juist uit, zodat een gewone cirkel later niet ineens halverwege omschakelt.
local function setStage(afterLaps, r, speedKmh, gear)
  st.after = afterLaps or 0
  st.radius = r or radius
  st.speed = speedKmh or cfg.speed
  st.gear = gear or cfg.driveGear
  st.done = false
  log('I', 'pitcrewDriftAi', string.format('stap 2 staat klaar: na %d rondjes bak %d, %.0f km/h, straal %.0f',
    st.after, st.gear, st.speed, st.radius))
end

local function setConfig(values)
  if type(values) ~= 'table' then return end
  for k, v in pairs(values) do
    if cfg[k] ~= nil and type(v) == 'number' then cfg[k] = v end
  end
end

local function setSigns(yaw, steer)
  if yaw then SIGN_YAW = yaw >= 0 and 1 or -1 end
  if steer then SIGN_STEER = steer >= 0 and 1 or -1 end
end

-- ─── de regelaar ────────────────────────────────────────────────────────────

local lastStatus = 'uit'

local function update(dt)
  -- Meten hoe vaak en met welke stap deze regelaar draait. Dat is geen detail: hij
  -- hangt aan de beeldfunctie, dus bij een versnelde simulatie krijgt hij per
  -- gesimuleerde seconde minder beurten.
  pitcrewTicks = (pitcrewTicks or 0) + 1
  pitcrewLastDt = dt
  if state == 'off' then return end
  timer = timer + dt
  phaseTimer = phaseTimer + dt

  local pos = obj:getPosition()
  local vel = obj:getVelocity()
  local fwd = obj:getDirectionVector()
  local up = obj:getDirectionVectorUp()

  -- Op zijn kop: alles loslaten en remmen.
  if up.z < 0.3 then
    drive(0, 0, 1, 1, 0)
    return
  end

  local flen = math.sqrt(fwd.x * fwd.x + fwd.y * fwd.y)
  if flen < 0.01 then return end
  local fx, fy = fwd.x / flen, fwd.y / flen
  local rx, ry = fy, -fx -- rechts van de auto, plat gerekend

  -- Zit hij ergens tegenaan? Dan eerst een stukje achteruit; vooruit blijven duwen
  -- levert niets op.
  local speedNow = math.sqrt(vel.x * vel.x + vel.y * vel.y) * 3.6
  if timer < reverseUntil then
    local c = controller.mainController
    if c and type(c.shiftToGearIndex) == 'function' and (electrics.values.gearIndex or 0) ~= -1
       and timer - lastShift > cfg.shiftCooldown then
      c.shiftToGearIndex(-1)
      lastShift = timer
    end
    drive(0, 0.4, 0, 0, nil)
    lastStatus = 'achteruit, zat vast'
    return
  end
  local clearAhead = lookAhead(pos.x, pos.y, pos.z, fx, fy)
  -- Tijdens het volgen niet: die regeling zet hem stil en achteruit, en een auto die
  -- stilstaat midden op een baan waar iemand anders 40 rijdt is geen veilige volger
  -- maar een obstakel.
  -- Vastzitten met een muur ervoor is maar één manier. In het zand naast de baan
  -- stond hij honderd seconden met gas op nul km/h zonder dat er iets vóór hem zat:
  -- niets zag hem vastzitten, en de meting was verspild. Gas geven zonder rijden is
  -- net zo goed vastzitten - het duurt alleen wat langer voor je het zeker weet.
  local vastNa = nil
  if clearAhead < cfg.stuckClear then vastNa = cfg.stuckAfter
  elseif lastGas > 0.2 then vastNa = cfg.stallAfter end
  if not tr.id and vastNa and speedNow < cfg.stuckSpeed then
    stuckTimer = stuckTimer + dt
    if stuckTimer > vastNa then
      stuckTimer = 0
      stuckCount = stuckCount + 1
      reverseUntil = timer + cfg.reverseSeconds
      -- Vastgezeten is de drift kwijt: de rondjes op een rij zijn voorbij.
      lap.loops, lap.eights, lap.sweep, lap.theta = 0, 0, 0, nil
      lap.time, lap.drift = 0, 0
      if stuckCount >= cfg.stuckGiveUp then
        log('E', 'pitcrewDriftAi', 'blijft vastzitten, stopt ermee')
        stop()
        return
      end
      log('I', 'pitcrewDriftAi', string.format('zat vast (%d), gaat achteruit', stuckCount))
    end
  else
    stuckTimer = 0
  end

  local speed = math.sqrt(vel.x * vel.x + vel.y * vel.y)
  local speedKmh = speed * 3.6

  grip, opBaan, ondergrond = readSurface()

  -- Kapot? Dan heeft doorrijden geen zin meer.
  schade = (beamstate and beamstate.damage) or 0
  if schade > cfg.maxDamage then
    log('E', 'pitcrewDriftAi', string.format('schade %.0f, dat is te veel - gestopt', schade))
    stop()
    return
  end

  -- Waar glijdt hij heen? Niet waar zijn neus wijst - in een drift scheelt dat tot
  -- veertig graden, en het is de kant van de snelheidsvector waar de muur staat.
  -- Niet één straal langs de glijrichting maar een waaier eromheen. Een driftende auto
  -- schuift zijwaarts; de muur waar hij tegenaan gaat ligt dan naast de snelheidsvector,
  -- niet erop. Op de zuidkant van deze baan staat een vangrail op negen meter, en met
  -- één straal recht vooruit zag hij die niet - daar strandde elke ronde.
  local clearTravel = cfg.scanRange
  if speed > 2 then
    -- Waaier smal houden. Met plus en min veertig graden ziet hij op een weg van zeven
    -- meter bijna altijd iets, remt hij vrijwel doorlopend, en komt hij niet verder dan
    -- een elfde van de ronde. Onbeslist of een bredere waaier met de juiste afstanden
    -- wél helpt; met deze cijfers is smal beter.
    local vx, vy = vel.x / speed, vel.y / speed
    for _, deg in ipairs({ -15, 0, 15 }) do
      local a = math.rad(deg)
      local c2, s2 = math.cos(a), math.sin(a)
      local d = castFlat(pos.x, pos.y, pos.z, vx * c2 - vy * s2, vx * s2 + vy * c2, cfg.scanRange)
      if d < clearTravel then clearTravel = d end
    end
  end

  -- Slip: waar hij heen gaat, ten opzichte van waar zijn neus wijst.
  local slipDeg = 0
  if speed > 1 then
    slipDeg = math.deg(math.atan2(vel.x * rx + vel.y * ry, vel.x * fx + vel.y * fy))
  end

  -- Hoe hard die hoek loopt. Ruw frame-op-frame is dat te rommelig om gas op te geven,
  -- dus strijken we het glad over ongeveer een tiende seconde.
  if dt > 0 then
    local raw = (slipDeg - lastSlip) / dt
    slipRate = slipRate + (raw - slipRate) * clamp(dt / 0.1, 0, 1)
  end
  lastSlip = slipDeg

  -- Meerijden achter een andere auto. Dit staat vóór alles: geen drift, geen kick,
  -- geen straalregeling - alleen rustig volgen op afstand. Het gat wordt van hart tot
  -- hart gemeten, dus de auto's staan er ruim een autolengte minder ver uit elkaar uit.
  if tr.id then
    local other = stateOf(tr.id)
    if not (other and other.pos) then
      drive(0, 0, 0.4, 0, nil)
      lastStatus = 'wie moet ik volgen?'
      return
    end
    local gapNow = math.sqrt((other.pos.x - pos.x) ^ 2 + (other.pos.y - pos.y) ^ 2)
    local theirSpeed = 0
    if other.vel then
      theirSpeed = math.sqrt(other.vel.x * other.vel.x + other.vel.y * other.vel.y) * 3.6
    end
    -- Broodkruimel erbij zodra hij weer een stuk verder is.
    local lastX = tr.tail >= tr.head and tr.bx[tr.tail] or nil
    if not lastX or math.sqrt((other.pos.x - tr.bx[tr.tail]) ^ 2
                              + (other.pos.y - tr.by[tr.tail]) ^ 2) >= cfg.trailCrumbStep then
      tr.tail = tr.tail + 1
      tr.bx[tr.tail], tr.by[tr.tail] = other.pos.x, other.pos.y
    end
    -- De oudste kruimel is waar wij heen gaan; is hij gehad, dan de volgende.
    while tr.head < tr.tail do
      local d = math.sqrt((tr.bx[tr.head] - pos.x) ^ 2 + (tr.by[tr.head] - pos.y) ^ 2)
      if d > cfg.trailCrumbReach then break end
      tr.bx[tr.head], tr.by[tr.head] = nil, nil
      tr.head = tr.head + 1
    end
    local ax, ay = other.pos.x, other.pos.y
    if tr.head <= tr.tail then ax, ay = tr.bx[tr.head], tr.by[tr.head] end
    local want = wrapAngle(math.atan2(ay - pos.y, ax - pos.x) - math.atan2(fy, fx))
    local steerNow = SIGN_STEER * clamp(want * cfg.approachSteer, -1, 1)

    local wantSpeed = clamp(theirSpeed + (gapNow - tr.gap) * cfg.trailGain,
                            0, cfg.trailMaxKmh)
    -- Niet harder dan de bocht toelaat. R = afgelegde lengte gedeeld door de hoek die
    -- hij daarin draait; v = wortel(a * R).
    local look, turn, dist = tr.head, 0, 0
    local px, py, lastAng = pos.x, pos.y, nil
    while look <= tr.tail and dist < cfg.trailLookAhead do
      local dx, dy = tr.bx[look] - px, tr.by[look] - py
      local seg = math.sqrt(dx * dx + dy * dy)
      if seg > 0.5 then
        local ang = math.atan2(dy, dx)
        if lastAng then turn = turn + math.abs(wrapAngle(ang - lastAng)) end
        lastAng, dist, px, py = ang, dist + seg, tr.bx[look], tr.by[look]
      end
      look = look + 1
    end
    if turn > 0.05 and dist > 1 then
      wantSpeed = math.min(wantSpeed, math.sqrt(cfg.trailLatAccel * (dist / turn)) * 3.6)
    end

    -- Is het gat groot, dan ook echt doorrijden. Stapvoets rondkruipen is hier het
    -- gevaar, niet de snelheid.
    if gapNow > tr.gap * 2 and wantSpeed < cfg.trailMinRollKmh then
      wantSpeed = cfg.trailMinRollKmh
    end
    local gas, brakeNow = 0, 0
    if gapNow < cfg.trailPanicGap then
      -- Te dichtbij: alleen nog remmen. Aanrijden is het enige wat echt niet mag.
      gas, brakeNow = 0, 0.7
      wantSpeed = 0
    else
      local err = wantSpeed - speedKmh
      if err > 1 then
        gas = clamp(0.12 + err * 0.02, 0, cfg.trailMaxThrottle) * tractionCap(speed)
      elseif err < -1 then
        brakeNow = clamp(-err * 0.05, 0, 0.5)
      end
    end
    -- En nooit ergens tegenaan: de omgevingsmeting gaat hier ook voor.
    if clearTravel < cfg.trailStopFrom and speedKmh > 8 then
      gas, brakeNow = 0, math.max(brakeNow, 0.5)
    end
    ensureGear(speedKmh)
    drive(steerNow, gas, brakeNow, 0, nil)
    lastStatus = string.format('volgen: gat %.1f m, %.0f->%.0f km/h (jij %.0f), %d kruimels',
      gapNow, speedKmh, wantSpeed, theirSpeed, tr.tail - tr.head + 1)
    return
  end

  -- Route: is het volgende punt gehaald, dan schuiven we op. Dit hoort vóór de
  -- aanloop te staan, niet erna: die eindigt op een return, en tijdens het aanrijden
  -- (en dus de hele tijd bij alleen rondrijden) schoof het punt daardoor nooit op. De
  -- auto reed netjes naar het eerste punt, bleef er daarna op mikken, schoot er
  -- voorbij en keerde om - naar rechts, precies de verkeerde kant.
  if rt.on and rt.n > 0 then
    local ax, ay = rt.x[rt.at], rt.y[rt.at]
    -- Hoe ver naast de hartlijn tussen het vorige en het huidige punt?
    local prev = (rt.at - 2) % rt.n + 1
    rt.off = distToSegment(pos.x, pos.y, rt.x[prev], rt.y[prev], ax, ay)
    -- Kwijt of terug?
    if rt.off > cfg.routeLostDist then
      if not rt.lost then
        rt.lost = true
        log('I', 'pitcrewDriftAi', string.format('%.0f m naast de lijn, eerst terug', rt.off))
        setPhase('launch')
      end
    elseif rt.lost and rt.off < cfg.routeWidth then
      rt.lost = false
      log('I', 'pitcrewDriftAi', 'weer op de lijn')
    end

    rt.time = rt.time + dt
    -- Op de baan of niet is geen kwestie van afstand tot een lijn maar van wat er
    -- onder de banden ligt. Asfalt, rots, kinderkopjes en een kerb tellen mee; gras,
    -- grind en aarde niet. Dat is de eerlijke maat, en meteen de maat die de speler
    -- bedoelde toen hij zei dat ik de halve ronde naast de weg reed.
    if opBaan >= 0.5 then rt.onroad = rt.onroad + dt end
    if rt.off > rt.worst then rt.worst = rt.off end

    if math.sqrt((ax - pos.x) ^ 2 + (ay - pos.y) ^ 2) < cfg.routeReach then
      rt.at = rt.at + 1
      if rt.at > rt.n then
        if rt.loop then
          rt.at = 1
          local part = rt.time > 0 and rt.onroad / rt.time or 0
          if part >= cfg.routeOnRoadPart then
            rt.laps = rt.laps + 1
            log('I', 'pitcrewDriftAi', string.format(
              'ronde %d rond (%.0f%% met de banden op de baan, max %.0f m naast de lijn)',
              rt.laps, part * 100, rt.worst))
          else
            rt.laps = 0
            log('I', 'pitcrewDriftAi', string.format(
              'ronde telt niet: maar %.0f%% met de banden op de baan', part * 100))
          end
          rt.time, rt.onroad, rt.worst = 0, 0, 0
        else
          stop()
          return
        end
      end
    end
  end

  -- Flick vanuit de aanloop. Hij stond in het mikpunt-blok, en dat wordt alleen
  -- bereikt als hij al drift - terwijl een flick er juist is om een drift te beginnen.
  -- Daardoor is hij nooit één keer afgegaan.
  if rt.on and rt.n > 2 and not rt.cruise then
    pitcrewFlickReden = pitcrewFlickReden or {}
    local r = pitcrewFlickReden
    if timer < fl.until_ then r.bezig = (r.bezig or 0) + 1
    elseif timer - fl.last <= cfg.flickCooldown then r.wachttijd = (r.wachttijd or 0) + 1
    elseif math.abs(slipDeg) >= cfg.flickMaxSlip then r.staatAlDwars = (r.staatAlDwars or 0) + 1
    elseif speedKmh <= cfg.entrySpeed * 0.7 then r.telangzaam = (r.telangzaam or 0) + 1
    else r.magWel = (r.magWel or 0) + 1 end
  end
  if rt.on and rt.n > 2 and not rt.cruise and timer >= fl.until_
     and timer - fl.last > cfg.flickCooldown
     and math.abs(slipDeg) < cfg.flickMaxSlip
     and speedKmh > cfg.entrySpeed * 0.7 then
    -- De bocht meten over een vaste afstand, niet over twee punten. Met punten van
    -- drie meter is de koersverandering per punt in een bocht van 25 meter maar zeven
    -- graden, dus een drempel van 35 ging nooit af. Nu: de koers van het eerste stuk
    -- tegen de koers van het stuk daarna, elk cfg.cornerLookM lang.
    local j1 = rt.at
    local ax, ay, bx, by, cx, cy = rt.x[j1], rt.y[j1], nil, nil, nil, nil
    local liep, j = 0, j1
    for _ = 1, rt.n do
      local k = j % rt.n + 1
      liep = liep + math.sqrt((rt.x[k] - rt.x[j]) ^ 2 + (rt.y[k] - rt.y[j]) ^ 2)
      j = k
      if not bx and liep >= cfg.cornerLookM then bx, by = rt.x[k], rt.y[k] end
      if liep >= cfg.cornerLookM * 2 then cx, cy = rt.x[k], rt.y[k] break end
    end
    local qx1, qy1 = (bx or ax) - ax, (by or ay) - ay
    local qx2, qy2 = (cx or ax) - (bx or ax), (cy or ay) - (by or ay)
    if (qx1 * qx1 + qy1 * qy1) > 1 and (qx2 * qx2 + qy2 * qy2) > 1 then
      local bocht = math.deg(wrapAngle(math.atan2(qy2, qx2) - math.atan2(qy1, qx1)))
      local naar = math.sqrt((rt.x[j1] - pos.x) ^ 2 + (rt.y[j1] - pos.y) ^ 2)
      pitcrewFlickReden.bochtGezien = math.floor(bocht)
      pitcrewFlickReden.afstand = math.floor(naar)
      if math.abs(bocht) < cfg.flickFromDeg then
        pitcrewFlickReden.bochtTeklein = (pitcrewFlickReden.bochtTeklein or 0) + 1
      elseif naar >= cfg.flickBeforeM then
        pitcrewFlickReden.nogTever = (pitcrewFlickReden.nogTever or 0) + 1
      end
      if math.abs(bocht) >= cfg.flickFromDeg and naar < cfg.flickBeforeM then
        pitcrewFlicks = (pitcrewFlicks or 0) + 1
        fl.dir = bocht > 0 and 1 or -1
        fl.until_ = timer + cfg.flickTime
        fl.last = timer
        direction, nextDirection = fl.dir, fl.dir
        setPhase('drift')
        -- Krappe bocht: handrem erbij, meteen na de flick.
        if math.abs(bocht) >= cfg.handbrakeFromDeg then
          pullUntil = timer + cfg.flickTime + cfg.handbrakeTime
          pitcrewPulls = (pitcrewPulls or 0) + 1
        end
        log('I', 'pitcrewDriftAi', string.format('flick: bocht van %.0f graden op %.0f m',
          bocht, naar))
      end
    end
  end

  -- ── aanloop: rechtuit op snelheid komen ──────────────────────────────────
  ensureGear(speedKmh)

  if state == 'launch' then
    -- Volgen we iemand, dan eerst naar de cirkel om hem heen rijden.
    --
    -- Niet recht op hem af: dan rijdt hij er dwars doorheen en aan de andere kant weer
    -- weg, en begint het rondje opnieuw (gemeten: 6 m, dan 100 m, dan weer terug).
    -- Daarom mikt hij op een punt OP de cirkel, een stuk vooruit in de draairichting,
    -- zodat hij er als vanzelf langszij op uitkomt.
    local farAway, steerToTarget = false, 0
    if rt.on and rt.n > 0 then
      -- Bij een route stuurt hij tijdens het aanrijden al naar het eerste punt toe,
      -- anders rijdt hij rechtuit de baan af.
      local ax, ay = rt.x[rt.at], rt.y[rt.at]
      local want = wrapAngle(math.atan2(ay - pos.y, ax - pos.x) - math.atan2(fy, fx))
      steerToTarget = SIGN_STEER * clamp(want * cfg.approachSteer, -1, 1)
    elseif followId then
      local dx, dy = pos.x - centre.x, pos.y - centre.y
      local away = math.sqrt(dx * dx + dy * dy)
      farAway = math.abs(away - radius) > radius * cfg.approachBand
      if away > 0.5 then
        local ux, uy = dx / away, dy / away
        -- Hoe verder weg, hoe rechter hij op de cirkel af moet. Met een vaste voorsprong
        -- van 60 graden wees het mikpunt vanaf honderd meter bijna opzij, en cirkelde
        -- hij om je heen zonder ooit dichterbij te komen (50 -> 102 m).
        local a = math.rad(cfg.approachLeadDeg) * direction * clamp(radius / away, 0, 1)
        local ax = centre.x + (ux * math.cos(a) - uy * math.sin(a)) * radius
        local ay = centre.y + (ux * math.sin(a) + uy * math.cos(a)) * radius
        local want = wrapAngle(math.atan2(ay - pos.y, ax - pos.x) - math.atan2(fy, fx))
        steerToTarget = SIGN_STEER * clamp(want * cfg.approachSteer, -1, 1)
      end
    end

    -- Klaar om aan te zetten? Bij volgen pas als hij dicht bij de cirkel zit en niet
    -- te hard gaat; anders kwam hij op 30 m en 70 km/h aan bij een cirkel van 20 en
    -- sloeg hij meteen om.
    local ready
    if followId then
      ready = not farAway and speedKmh >= cfg.kickSpeedMin and speedKmh <= cfg.kickSpeedMax
    else
      -- Op een route is de doelsnelheid van die route de maat, niet de vaste
      -- aanzetsnelheid. Anders wacht hij op 40 km/h terwijl de route om 34 vraagt en
      -- begint het driften nooit - hij reed de hele ronde keurig rechtuit.
      ready = speedKmh >= (rt.on and math.min(cfg.entrySpeed, cfg.speed) or cfg.entrySpeed)
    end
    -- Rondrijden zonder te driften, of eerst de lijn terugvinden: dan niet aanzetten.
    if rt.cruise or rt.lost then ready = false end

    if not ready then
      -- Alleen opgeven als hij echt niet vooruitkomt terwijl hij wel wil. Op tijd
      -- alleen afkappen ging mis bij een nadering van zestig meter, en stilstaan
      -- omdat de auto die we volgen ook stilstaat is geen vastzitten - daar zette hij
      -- zichzelf netjes op zeventien meter achter Andre uit.
      if phaseTimer > 25 and speedKmh < 5 and not rt.on
         and (not followId or speedOf(followId) > 10) then
        stop()
      end

      -- Volgen: naar het punt achter hem, op zijn tempo. Niet op hem af met alles
      -- wat je hebt; hij rijdt een voorspelbare lijn, daar kun je gewoon op aanhaken.
      if followId then
        local aim, theirSpeed = chasePoint(followId)
        local theirPos = positionOf(followId)
        if aim then
          local ax, ay = aim.x - pos.x, aim.y - pos.y
          local toAim = math.sqrt(ax * ax + ay * ay)
          local want = wrapAngle(math.atan2(ay, ax) - math.atan2(fy, fx))
          local steerNow = SIGN_STEER * clamp(want * cfg.approachSteer, -1, 1)

          -- Tempo: het zijne, plus een beetje om het gat te sluiten of te laten vallen.
          local wantSpeed = theirSpeed + clamp(toAim * cfg.paceGain, -cfg.paceSwing, cfg.paceSwing)

          -- Te dicht op hem: eruit. Anders rijden we hem aan, en dat is geen tandem.
          local gap = toAim
          if theirPos then
            gap = math.sqrt((theirPos.x - pos.x) ^ 2 + (theirPos.y - pos.y) ^ 2)
          end
          if gap < cfg.minGap then wantSpeed = math.min(wantSpeed, theirSpeed - 10) end

          -- En niet ergens tegenaan.
          local clear, freeSide = lookAhead(pos.x, pos.y, pos.z, fx, fy)
          if clear < cfg.wallSlowFrom then
            wantSpeed = wantSpeed * clamp(clear / cfg.wallSlowFrom, 0.15, 1)
            steerNow = clamp(steerNow + SIGN_STEER * clamp(freeSide / cfg.wallRange, -1, 1)
                                        * cfg.wallSteer, -1, 1)
          end

          wantSpeed = clamp(wantSpeed, 0, cfg.approachSpeedMax)
          local err = wantSpeed - speedKmh
          local gas, brakeNow = 0, 0
          if err > 1 then
            local ramp = math.min(speedKmh / math.max(cfg.launchFullKmh, 1), 1)
            gas = math.min(cfg.launchThrottle + (1 - cfg.launchThrottle) * ramp, 0.85)
          elseif err < -2 then
            brakeNow = clamp(-err * 0.04, 0, 0.5)
          end
          drive(steerNow, gas, brakeNow, 0, nil)
          lastStatus = string.format('volgen: gat %.0f m, %.0f->%.0f km/h (jij %.0f)',
            gap, speedKmh, wantSpeed, theirSpeed)
          return
        end
      end

      -- Hoe dichterbij, hoe rustiger - maar wel altijd hard genoeg om hem bij te
      -- houden. Zonder dat laatste kroop hij op 18 km/h achter een auto van 45 aan en
      -- kwam hij er nooit; en 18 lag ook nog eens onder de snelheid die nodig is om
      -- te mogen aanzetten, dus het liep helemaal vast.
      local wantSpeed = rt.on and cfg.speed or cfg.entrySpeed
      if rt.on then
        wantSpeed = math.min(wantSpeed,
          routeCornerSpeed(pos.x, pos.y, cfg.routeLatAccel * grip))
      end
      if followId then
        local dx, dy = pos.x - centre.x, pos.y - centre.y
        local away = math.sqrt(dx * dx + dy * dy)
        local theirs = speedOf(followId)
        if farAway then
          wantSpeed = clamp(math.max(math.abs(away - radius) * cfg.approachSpeedPerMetre,
                                     theirs + cfg.catchUpMargin),
                            cfg.approachSpeedMin, cfg.approachSpeedMax)
        else
          -- Bij de cirkel: meelopen met zijn tempo, binnen het venster waarin we
          -- mogen aanzetten.
          wantSpeed = clamp(theirs + 3, cfg.kickSpeedMin + 2, cfg.kickSpeedMax - 2)
        end
      end

      -- Iets voor de neus? Dan gas terug en naar de ruime kant sturen.
      local clear, freeSide = lookAhead(pos.x, pos.y, pos.z, fx, fy)
      local steerNow = steerToTarget
      if speedKmh > 5 then
        local l2 = castFlat(pos.x, pos.y, pos.z, -fy, fx, cfg.centreRange)
        local r2 = castFlat(pos.x, pos.y, pos.z, fy, -fx, cfg.centreRange)
        if l2 < cfg.centreRange and r2 < cfg.centreRange then
          steerNow = clamp(steerNow + clamp((r2 - l2) * cfg.centreGain,
                                            -cfg.centreMax, cfg.centreMax), -1, 1)
        end
      end
      if clear < cfg.wallSlowFrom then
        wantSpeed = wantSpeed * clamp(clear / cfg.wallSlowFrom, 0.15, 1)
        steerNow = clamp(steerNow + SIGN_STEER * clamp(freeSide / cfg.wallRange, -1, 1)
                                    * cfg.wallSteer, -1, 1)
      end

      local err = wantSpeed - speedKmh
      local gas, brakeNow = 0, 0
      if err > 0 then
        local ramp = math.min(speedKmh / math.max(cfg.launchFullKmh, 1), 1)
        gas = math.min(cfg.launchThrottle + (1 - cfg.launchThrottle) * ramp, 0.8)
        -- Niet meer gas dan de banden kwijt kunnen.
        gas = gas * tractionCap(speed)
      else
        brakeNow = clamp(-err * 0.04, 0, 0.6)
      end
      drive(steerNow, gas, brakeNow, 0, nil)
      lastStatus = string.format('nadering %.0f->%.0f km/h, ruimte %.0f m%s',
        speedKmh, wantSpeed, clear, farAway and ' (onderweg)' or '')
      -- Ook hier meeschrijven. Alleen de driftfase opschrijven geeft een veel te
      -- mooi beeld: dan lijkt hij de hele ronde te driften terwijl hij grotendeels
      -- gewoon aan het rijden is.
      if trace.on and timer - trace.t >= 0.1 then
        trace.t, trace.n = timer, trace.n + 1
        trace.rows[trace.n] = string.format('%.1f aanloop %.0f %.0f 0 %d %.0f %.2f %.2f %.1f %.1f %.0f',
          timer, slipDeg, speedKmh, electrics.values.gearIndex or 0, opBaan * 100,
          gas, brakeNow, pos.x, pos.y, schade)
      end
      return
    end
    -- Nu pas de cirkel vastleggen, naast waar hij nu rijdt. Bij volgen niet: dan is
    -- het middelpunt de auto die we volgen, en dat schuift elke frame mee.
    -- Op een route niet meteen met een clutch kick beginnen. Hij staat dan stil aan het
    -- begin, moet in zevenentwintig meter op snelheid komen, en zet precies in de
    -- krapste bocht aan - waar hij rondgaat. De flick doet het aanzetten wel, en die
    -- gaat af als er een bocht aankomt. Met een aanloop (vanaf punt 60) haalde hij 93%
    -- van de ronde; vanaf stilstand strandde hij in de eerste bocht.
    if rt.on then
      setPhase('drift')
      log('I', 'pitcrewDriftAi', string.format('op snelheid (%.0f km/h), rijdt de lijn; '
        .. 'de flick zet hem wel aan', speedKmh))
      return
    end
    if not followId then centreBeside() end
    if eg.on then
      -- Het tweede middelpunt ligt aan de andere kant van de auto, even ver weg. Waar
      -- hij nu rijdt is dus het kruispunt van de acht, en dat blijft het.
      eg.a.x, eg.a.y = centre.x, centre.y
      eg.b.x, eg.b.y = 2 * pos.x - centre.x, 2 * pos.y - centre.y
      eg.cross.x, eg.cross.y = pos.x, pos.y
      eg.onB, eg.set = false, true
    end
    setPhase('kick')
    log('I', 'pitcrewDriftAi', string.format('kick bij %.0f km/h, middelpunt %.0f,%.0f',
      speedKmh, centre.x, centre.y))
  end

  -- Volgen we iemand, dan verschuift het middelpunt met hem mee.
  if followId then
    -- Bewust niet "pos" noemen: dat is hierboven onze eigen positie al.
    local theirPos = positionOf(followId)
    if theirPos then centre.x, centre.y = theirPos.x, theirPos.y end

    -- Te ver weg: eerst weer naartoe rijden. Zonder dit bleef hij op honderd meter
    -- afstand een cirkel van twintig najagen, en dat loopt nergens op uit.
    local dx, dy = centre.x - pos.x, centre.y - pos.y
    if state ~= 'launch' and math.sqrt(dx * dx + dy * dy) > radius * cfg.reapproachFactor then
      setPhase('launch')
      lastStatus = 'te ver weg, opnieuw naartoe'
      return
    end
  end

  -- ── waar hij heen moet ──────────────────────────────────────────────────
  local aimDirection = state == 'transition' and nextDirection or direction
  local ux, uy = pos.x - centre.x, pos.y - centre.y
  local r = math.sqrt(ux * ux + uy * uy)
  if r < 0.5 then r = 0.5 end
  ux, uy = ux / r, uy / r

  -- Rondjes tellen: de opgetelde hoek om het middelpunt, in de richting waarin hij
  -- hoort te draaien. Bij volgen slaat dit nergens op - dan schuift het middelpunt elke
  -- frame mee - dus dan laten we het.
  if not followId and not rt.on then
    local theta = math.atan2(pos.y - centre.y, pos.x - centre.x)
    if lap.theta then
      lap.sweep = lap.sweep + math.deg(wrapAngle(theta - lap.theta)) * direction
    end
    lap.theta = theta
    lap.time = lap.time + dt
    if math.abs(slipDeg) >= cfg.countSlipDeg then lap.drift = lap.drift + dt end
    -- Een cirkel maakt het rondje af op 360 graden; een acht draait om zodra hij weer
    -- langs het kruispunt komt.
    local done
    if eg.on and eg.set then
      local cx, cy = pos.x - eg.cross.x, pos.y - eg.cross.y
      local toCross = math.sqrt(cx * cx + cy * cy)
      done = (lap.sweep >= cfg.eightMinSweep and toCross < cfg.eightCrossRadius)
             or lap.sweep >= cfg.eightMaxSweep
    else
      done = lap.sweep >= 360
    end
    if done and state ~= 'transition' then
      local part = lap.time > 0 and lap.drift / lap.time or 0
      if part >= cfg.countDriftPart then
        lap.loops = lap.loops + 1
        lap.eights = math.floor(lap.loops / 2)
        log('I', 'pitcrewDriftAi', string.format('rondje %d rond (%.0f km/h, straal %.1f, %.0f%% dwars)',
          lap.loops, speedKmh, r, part * 100))

        -- Tweede stap van de oefening: een versnelling hoger, ruimer en harder. De
        -- bak gaat vanzelf omhoog zodra hij op snelheid is (zie ensureGear), dus hier
        -- hoeft alleen het doel te veranderen.
        if st.after > 0 and not st.done and lap.loops >= st.after then
          st.done = true
          radius = st.radius
          cfg.speed = st.speed
          cfg.driveGear = st.gear
          -- Bij een acht verschuiven de twee middelpunten mee naar de nieuwe straal.
          -- Het kruispunt blijft waar het lag, dus de acht blijft op dezelfde plek
          -- liggen en wordt alleen groter.
          if eg.on and eg.set then
            local ax, ay = eg.a.x - eg.cross.x, eg.a.y - eg.cross.y
            local len = math.sqrt(ax * ax + ay * ay)
            if len > 0.1 then
              ax, ay = ax / len * radius, ay / len * radius
              eg.a.x, eg.a.y = eg.cross.x + ax, eg.cross.y + ay
              eg.b.x, eg.b.y = eg.cross.x - ax, eg.cross.y - ay
            end
          end
          log('I', 'pitcrewDriftAi', string.format('stap 2: bak %d, %.0f km/h, straal %.0f',
            cfg.driveGear, cfg.speed, radius))
        end
      else
        lap.loops, lap.eights = 0, 0
        log('I', 'pitcrewDriftAi', string.format('rondje gereden maar niet gedrift (%.0f%% dwars), teller terug',
          part * 100))
      end
      lap.sweep, lap.theta = 0, nil
      lap.time, lap.drift = 0, 0
      -- De andere kant op. Het nieuwe middelpunt komt aan de andere kant van de auto te
      -- liggen, dus precies hier ligt het kruispunt van de acht.
      if eg.on then beginTransition() end
    end
  end

  local wx, wy
  local slipTargetDeg = cfg.slipTargetDeg
  if rt.on and rt.n > 0 then
    -- Mikpunt: een stuk vooruit langs de route, niet het eerstvolgende punt.
    local ax, ay = rt.x[rt.at], rt.y[rt.at]
    local weg = math.sqrt((ax - pos.x) ^ 2 + (ay - pos.y) ^ 2)
    local kk, ii = 0, rt.at
    while weg < cfg.routeAimAhead and kk < rt.n do
      local jj = ii % rt.n + 1
      weg = weg + math.sqrt((rt.x[jj] - rt.x[ii]) ^ 2 + (rt.y[jj] - rt.y[ii]) ^ 2)
      ax, ay, ii, kk = rt.x[jj], rt.y[jj], jj, kk + 1
    end
    wx, wy = ax - pos.x, ay - pos.y
    -- Welke kant draait de bocht die eraan komt? Dat bepaalt de driftrichting: het
    -- stuk van hier naar het punt, tegen het stuk daarna.
    -- De bocht die eraan komt, een paar punten vooruit: zo begint de overgang voordat
    -- hij er middenin zit.
    local wantDir, zicht = direction, 0
    for k = 0, math.floor(cfg.routeFlipLead) do
      local i1 = (rt.at - 1 + k) % rt.n + 1
      local i2 = i1 % rt.n + 1
      local i3 = i2 % rt.n + 1
      local ux1, uy1 = rt.x[i2] - rt.x[i1], rt.y[i2] - rt.y[i1]
      local ux2, uy2 = rt.x[i3] - rt.x[i2], rt.y[i3] - rt.y[i2]
      if (ux1 * ux1 + uy1 * uy1) > 1 and (ux2 * ux2 + uy2 * uy2) > 1 then
        local turn = math.deg(wrapAngle(math.atan2(uy2, ux2) - math.atan2(uy1, ux1)))
        if math.abs(turn) > math.abs(zicht) then zicht = turn end
      end
    end
    if zicht > cfg.routeFlipDeg then wantDir = 1
    elseif zicht < -cfg.routeFlipDeg then wantDir = -1 end
    pitcrewZicht = zicht
    if wantDir ~= direction and state == 'drift' then
      log('I', 'pitcrewDriftAi', string.format('bocht draait om (%.0f graden vooruit), overgang', zicht))
      beginTransition(wantDir)
    elseif state == 'drift' and math.abs(zicht) >= cfg.flickFromDeg
           and math.abs(slipDeg) < cfg.flickMaxSlip
           and timer - fl.last > cfg.flickCooldown and timer >= fl.until_ then
      -- Bocht eraan en hij staat nog recht: flick hem los. Eerst de andere kant op.
      fl.dir = zicht > 0 and 1 or -1
      fl.until_ = timer + cfg.flickTime
      fl.last = timer
      direction = fl.dir
      log('I', 'pitcrewDriftAi', string.format('flick voor een bocht van %.0f graden', zicht))
    end
  elseif followId then
    -- Volgen: niet om hem heen cirkelen maar zijn lijn volgen. Het mikpunt ligt een
    -- stuk achter hem; daar rijden we dwars naartoe. Dat is wat tandem is - achter
    -- hem aan op zijn tempo, niet rondjes om hem heen. Om hem heen draaien eindigde
    -- in een aanrijding op zes meter.
    local aim = chasePoint(followId)
    if not aim then return end
    wx, wy = aim.x - pos.x, aim.y - pos.y
    -- Vlak bij het mikpunt niet meer bijsturen op richting: dan is het gas de baas.
    if math.sqrt(wx * wx + wy * wy) < 2 then wx, wy = fx, fy end
  else
    -- Cirkel: langs de raaklijn, met een correctie naar de juiste straal.
    local tx, ty = -uy * aimDirection, ux * aimDirection
    local radiusError = clamp((r - radius) / radius, -1, 1)
    wx, wy = tx - ux * radiusError * cfg.radiusGain, ty - uy * radiusError * cfg.radiusGain
    slipTargetDeg = clamp(cfg.slipTargetDeg * (1 + cfg.radiusAngleGain * radiusError),
                          cfg.slipTargetMin, cfg.slipTargetMax)
    slipTargetDeg = math.min(slipTargetDeg, cfg.slipTargetMin + speedKmh * cfg.slipPerKmh)
  end
  local wlen = math.sqrt(wx * wx + wy * wy)
  if wlen < 0.01 then return end
  wx, wy = wx / wlen, wy / wlen

  -- In een drift wijst de neus naar de binnenkant. Met rechts = (fy, -fx) geldt
  -- slip = koershoek - rijrichtinghoek, dus de gewenste koers is de gewenste
  -- rijrichting PLUS de drifthoek. Controle: linksom, auto ten oosten van het
  -- middelpunt, rijrichting noord -> neus noordwest, kont naar buiten. Klopt.
  -- De neus hoort scheef te staan ten opzichte van waar hij heen glijdt - maar met de
  -- hoek die hij WERKELIJK heeft, niet met de hoek die we willen. Met de doelhoek erin
  -- vroeg de regeling ook om een scheve neus als de auto helemaal niet gleed, en dan
  -- stuurt hij simpelweg tweeendertig graden de weg af. Op een brede vlakte valt dat
  -- weg in de cirkel; op een smalle baan ligt hij binnen dertig meter in de muur.
  --
  -- Zo geformuleerd stuurt hij de RIJRICHTING naar de lijn toe, wat de hoek ook is. De
  -- hoek zelf komt van het gas, precies zoals het hoort.
  local slipTarget = math.rad(slipDeg)
  local cosB, sinB = math.cos(slipTarget), math.sin(slipTarget)
  local hx = wx * cosB - wy * sinB
  local hy = wx * sinB + wy * cosB

  local headingError = wrapAngle(math.atan2(hy, hx) - math.atan2(fy, fx))
  -- Op een cirkel hoort er een vaste draaisnelheid bij: snelheid gedeeld door de
  -- straal. Op een route niet - daar is de bocht nu eens krap en dan weer recht, en een
  -- vaste draaiwens is gewoon een permanente stuurkracht die hem van de lijn duwt. Bij
  -- 40 km/h en een aangenomen straal van 30 m was dat 0,37 rad/s, doorlopend, ook op
  -- een recht stuk. Op een route dempt deze term alleen nog: gewenste draaiing nul, de
  -- richting komt van de koersfout.
  local yawWanted = rt.on and 0 or (aimDirection * speed / radius)
  local yawNow = SIGN_YAW * obj:getYawAngularVelocity()

  -- Tegensturen als hoofdmoot: positief is in BeamNG naar rechts, en bij een positieve
  -- slip glijdt hij naar links weg, dus dan moet het stuur naar rechts. Precies wat de
  -- redding hieronder ook doet - alleen nu de hele tijd, niet pas als het misgaat.
  -- Hoe scheef ligt hij in de weg? Links en rechts opzij kijken; is er aan één kant
  -- meer ruimte, dan ligt het midden die kant op.
  local midden = 0
  if speed > 2 then
    local links = castFlat(pos.x, pos.y, pos.z, -fy, fx, cfg.centreRange)
    local rechts = castFlat(pos.x, pos.y, pos.z, fy, -fx, cfg.centreRange)
    -- Alleen als hij allebei de randen ziet; anders weet hij niet waar het midden is.
    if links < cfg.centreRange and rechts < cfg.centreRange then
      midden = clamp((rechts - links) * cfg.centreGain, -cfg.centreMax, cfg.centreMax)
    end
  end

  local counter = clamp(slipDeg / cfg.catchSteerDeg, -1, 1) * cfg.counterGain
  local guide = cfg.headingGain
  if state == 'kick' or state == 'transition' then
    guide = cfg.initSteerGain
  else
    -- Hoe minder hoek, hoe meer het stuur weer mag richten.
    local lost = clamp(1 - math.abs(slipDeg) / math.max(cfg.lostSteerFrom, 1), 0, 1)
    guide = cfg.headingGain + (cfg.initSteerGain - cfg.headingGain) * lost
  end
  local steer = counter + midden + SIGN_STEER * (guide * headingError
                                                + cfg.yawGain * (yawWanted - yawNow))

  -- ── clutch kick: een korte puls, geen seconde vol gas ───────────────────
  -- Het stuur blijft gewoon de cirkel volgen; alleen gas en koppeling worden even
  -- overruled. Daarna vangt de gasregeling hieronder het op, precies zoals je zelf
  -- na een kick meteen gaat moduleren.
  if state == 'kick' then
    local kicking = phaseTimer < cfg.kickClutchTime
    drive(steer, cfg.kickThrottle, 0, 0, kicking and 1 or 0)
    lastStatus = string.format('clutch kick, slip %.0f', slipDeg)
    if not kicking then
      setPhase('drift')
      -- Pakte de kick niet (automaat: clutchOverride gaat voor onze invoer), dan is de
      -- handrem de noodgreep - net zoals Andre hem gebruikt om hem rond te trekken.
      if math.abs(slipDeg) < 5 and not panicUsed and electrics.values.clutchOverride ~= nil then
        panicUsed = true
        pull(cfg.panicBrakeTime)
        log('I', 'pitcrewDriftAi', 'koppeling wordt door de auto zelf geregeld, handrem gebruikt')
      end
    end
    return
  end

  local throttle
  if state == 'transition' then
    -- Een stukje van het gas en wachten tot de achterkant om is. Wel met de snelheid
    -- in de gaten: recht vooruit met een vast kwart gas versnelt hij juist, en dan komt
    -- hij er 15 km/h te hard uit. De nieuwe cirkel vraagt dan om meer hoek dan er bij
    -- die snelheid in zit en daar sloeg hij steevast op om - de acht strandde er twee
    -- keer op, op precies hetzelfde punt.
    -- Eerst helemaal eraf — dat gooit het gewicht naar voren en de kont los — en
    -- daarna meteen vol erop tot hij aan de nieuwe kant hoek heeft. Hier stond een
    -- snelheidsregeling omheen; die hoort hier niet. Tijdens een overgang gaat het niet
    -- om de snelheid maar om de achterwielen los houden.
    throttle = timer < snapUntil and 0 or cfg.transitionThrottle
    lastStatus = string.format('overgang %s, slip %.0f, %.0f km/h, gas %.2f',
      timer < snapUntil and 'los' or 'vol', slipDeg, speedKmh, throttle)
    -- Om zodra hij aan de nieuwe kant genoeg hoek heeft. Het teken van de slip hoort
    -- bij de draairichting: linksom is positief.
    if slipDeg * nextDirection > cfg.transitionExitSlipDeg then
      setPhase('drift')
      settleUntil = timer + cfg.settleSeconds
      log('I', 'pitcrewDriftAi', string.format('overgang klaar bij %.0f graden', slipDeg))
    elseif phaseTimer > cfg.transitionTimeout then
      -- Niet blijven wachten op een hoek die niet komt: hij stond een keer twaalf
      -- seconden op een kwart gas recht vooruit te wachten. Gewoon verder als drift;
      -- de gasregeling bouwt de hoek dan zelf weer op.
      setPhase('drift')
      settleUntil = timer + cfg.settleSeconds
      log('I', 'pitcrewDriftAi', 'overgang duurde te lang, verder als drift')
    end
  else
    -- Ver over de hoek heen: niet meer om de lijn denken maar hem redden. Vol
    -- tegensturen en gas terug naar het minimum, zoals je zelf ook doet als hij te ver
    -- omkomt. Zonder dit vroeg de straalregeling juist om nog meer hoek, precies op het
    -- moment dat hij al aan het omslaan was.
    -- Twee gevallen om te redden: te ver omgekomen, of naar de verkeerde kant weg.
    -- Dat tweede gebeurde bij een slordige start: hij hing dan op -50 graden terwijl de
    -- regeling een linkse cirkel bleef najagen, en die twee bleven elkaar tegenwerken.
    local wrongWay = slipDeg * aimDirection < -cfg.wrongWayDeg
    if math.abs(slipDeg) > slipTargetDeg + cfg.catchMargin or wrongWay then
      -- In de stuurafspraak van BeamNG: positief is naar rechts, en bij een positieve
      -- slip draait hij linksom weg, dus dan moet het stuur naar rechts.
      drive(clamp(slipDeg / cfg.catchSteerDeg, -1, 1), cfg.minDriftThrottle, 0,
            timer < pullUntil and 1 or 0, nil)
      lastStatus = string.format('redden slip %.0f straal %.1f %.0f km/h', slipDeg, r, speedKmh)
      straightTimer = 0
      return
    end

    -- Het gas bepaalt de hoek: te recht is meer gas, te dwars is een beetje lossen.
    local slipError = (slipTargetDeg - math.abs(slipDeg)) / math.max(slipTargetDeg, 1)
    -- Bij volgen rijden we op zijn tempo, niet op een vaste doelsnelheid.
    local wantSpeed = cfg.speed
    -- Op een route ook hier niet harder dan de bocht toelaat.
    if rt.on and cfg.routeDriftLatAccel > 0 then
      wantSpeed = math.min(wantSpeed,
        routeCornerSpeed(pos.x, pos.y, cfg.routeDriftLatAccel * grip))
    end
    -- En nooit harder dan er ruimte voor is: hoe minder vrije baan langs de
    -- glijrichting, hoe lager het doel. Zo draait hij vanzelf krapper bij een muur in
    -- plaats van er vol gas in te schuiven.
    if clearTravel < cfg.travelSlowFrom then
      wantSpeed = math.min(wantSpeed, clearTravel * cfg.travelSpeedPerMetre)
    end
    if followId then
      local theirPos = positionOf(followId)
      wantSpeed = speedOf(followId)
      if theirPos then
        local gap = math.sqrt((theirPos.x - pos.x) ^ 2 + (theirPos.y - pos.y) ^ 2)
        -- Te dicht op hem: gas eruit. Een tandem is naast elkaar, niet er bovenop.
        if gap < cfg.minGap then wantSpeed = math.max(0, wantSpeed - 20) end
      end
    end
    -- Een goede drift gaat op het gaspedaal alleen. Te langzaam is meer gas, te hard is
    -- een beetje lossen - dat kost even wat hoek, en die komt er met het gas weer in.
    -- Rem, koppeling en stuur zijn er voor als het gas alleen niet meer genoeg is.
    --
    -- Hier stond eerst dat te hard gaan nooit van het gas mocht komen maar altijd op
    -- de rem. Dat zette de auto permanent op twee pedalen tegelijk, en dat loopt slecht
    -- af: zie pedalBudget.
    local speedTerm = cfg.speedGain * (wantSpeed - speedKmh)
    -- Zolang de hoek er nog niet is, telt te hard gaan maar half mee: je moet er even
    -- doorheen. Hoek opbouwen kost gas, en als de snelheid dat gas meteen weer
    -- wegneemt komt hij er nooit. Eenmaal dwars remt de auto zichzelf af - een auto op
    -- veertig graden schuift meer dan hij rijdt - dus dan mag de snelheid het weer
    -- overnemen. Zonder dit bleef hij in een schuiver van 13 graden op 61 km/h hangen:
    -- stabiel, maar het is geen drift.
    if speedTerm < 0 then
      speedTerm = speedTerm * clamp(math.abs(slipDeg) / math.max(slipTargetDeg, 1), 0, 1)
    end
    throttle = cfg.baseThrottle + cfg.slipGain * slipError + speedTerm
             - cfg.slipRateGain * slipRate * aimDirection
    -- Ligt de drift eruit, dan eerst terug naar de lijn in plaats van hoek najagen.
    -- Vol gas op hoek nul jaagt hem alleen maar verder naar buiten; de hoek komt
    -- straks van de clutch kick, niet van het gaspedaal.
    -- Op een route is die gefitte straal geen maat voor 'te wijd': een recht stuk
    -- geeft een straal van honderden meters, en dan klemde het gas zich hier een hele
    -- ronde vast op baseThrottle. Gemeten: hoek mediaan 1 graad over 318 punten, gas
    -- mediaan precies 0,34 - de klem hield de drift tegen die hij moest redden.
    -- Op een route is de maat de afstand tot de lijn.
    local teWijd = rt.on and (rt.off > cfg.routeWidth)
                         or (not rt.on and r > radius * cfg.lostRadiusFactor)
    if math.abs(slipDeg) < cfg.lostSteerFrom and teWijd then
      throttle = math.min(throttle, cfg.baseThrottle)
    end

    -- Helemaal loslaten laat de auto rechttrekken en stilvallen; een echte coureur
    -- houdt er altijd wat gas op staan en stuurt de hoek daarmee bij. En andersom:
    -- vol gas laat niets over om mee bij te sturen.
    -- Geen extra plafond meer vlak na een overgang. Dat stond er toen hij er met 60
    -- km/h uit kwam en doorschoot; met de linkervoet erbij komt hij er nu op 42 uit en
    -- hield datzelfde plafond juist tegen dat er weer hoek in kwam. Het doorschieten
    -- vangt slipRateGain af, en dat doet het op het goede moment.
    throttle = clamp(throttle, cfg.minDriftThrottle, cfg.maxDriftThrottle)
    lastStatus = string.format('drift slip %.0f/%.0f (%+.0f/s) straal %.1f/%.0f %.0f km/h bak %d %.0ftpm gas %.2f rem %.2f',
      slipDeg, slipTargetDeg * aimDirection, slipRate, r, radius, speedKmh,
      electrics.values.gearIndex or 0, electrics.values.rpm or 0, throttle, lastBrake)

    -- Zakt de motor door, dan helpt gas geven niet meer: dan moeten de toeren omhoog
    -- met de koppeling.
    --
    -- Eerst stond hier de eis dat hij al dwars moest staan. Precies verkeerd om: waar
    -- hij die kick het hardst nodig heeft is vlak na een overgang, en daar staat hij
    -- per definitie recht. Hij hing daar elke keer op zo'n 1950 toeren te wachten tot
    -- het gas iets zou doen, en dat deed het niet - waarna de regeling hem als
    -- rechtgetrokken zag en helemaal opnieuw begon.
    if (electrics.values.rpm or 0) < cfg.bogRpm and speedKmh > cfg.blipAboveKmh
       and timer - lastBlip > cfg.blipCooldown then
      blip(cfg.blipTime)
      log('I', 'pitcrewDriftAi', string.format('motor zakt door (%.0f tpm), clutch kick',
        electrics.values.rpm or 0))
    end

    -- Een beetje hoek kwijt is geen ramp: daar is het gas voor. Pas als hij er echt
    -- een tijdje recht bij staat en nog snelheid heeft, zetten we hem opnieuw aan.
    --
    -- Maar niet vlak na een overgang: daar hoort hij door de nul heen te gaan, dat is
    -- precies wat een overgang is. Zonder deze uitzondering zag de regeling het
    -- kruispunt van de acht aan voor rechtgetrokken, zette hij opnieuw aan, en begon
    -- de telling van rondjes-op-een-rij bij elke acht opnieuw.
    local building = slipRate * aimDirection > cfg.buildingRate
    if math.abs(slipDeg) < 8 and timer >= settleUntil and not building then
      straightTimer = straightTimer + dt
      if straightTimer > cfg.straightSeconds and speedKmh > cfg.entrySpeed * 0.8 then
        straightTimer = 0
        setPhase('kick')
      end
    else
      straightTimer = 0
    end
  end

  if trace.on and timer - trace.t >= 0.1 then
    trace.t = timer
    trace.n = trace.n + 1
    trace.rows[trace.n] = string.format('%.1f %s %.0f %.0f %.0f %d %.0f %.2f %.2f %.1f %.1f %.0f',
      timer, state, slipDeg, speedKmh, math.deg(headingError),
      electrics.values.gearIndex or 0, opBaan * 100, throttle or 0, lastBrake,
      pos.x, pos.y, schade)
  end

  -- De flick zelf: tegen de bocht in sturen met wat rem, gas eraf. Daarna pakt de
  -- gewone regeling het op met de hoek die daaruit komt.
  if timer < fl.until_ then
    -- Weg van de bocht, niet erin: dat is de hele truc. SIGN_STEER zet de wereldkant
    -- om naar stuurinvoer, dus de bochtkant met een minteken ervoor.
    drive(-SIGN_STEER * fl.dir * cfg.flickSteer, cfg.flickThrottle, cfg.flickBrake, 0, nil)
    lastStatus = string.format('flick, slip %.0f, %.0f km/h', slipDeg, speedKmh)
    if trace.on and timer - trace.t >= 0.1 then
      trace.t, trace.n = timer, trace.n + 1
      trace.rows[trace.n] = string.format('%.1f flick %.0f %.0f 0 %d %.0f %.2f %.2f %.1f %.1f %.0f',
        timer, slipDeg, speedKmh, electrics.values.gearIndex or 0, opBaan * 100,
        cfg.flickThrottle, cfg.flickBrake, pos.x, pos.y, schade)
    end
    return
  end

  local handbrake = timer < pullUntil and 1 or 0

  -- Linkervoet: pas als het gas op is. Helemaal gelost en nog steeds te hard - dan pas
  -- komt de rem erbij, met het gas erop voor de hoek. Zo blijft het een correctie in
  -- plaats van een tweede gaspedaal dat de hele tijd tegenwerkt.
  local aimSpeed = followId and speedOf(followId) or cfg.speed
  if state == 'transition' or timer < settleUntil then
    aimSpeed = aimSpeed - cfg.settleSlowKmh
  end
  local overSpeed = speedKmh - aimSpeed
  local brakeNow = 0
  -- "Het gas is niet meer genoeg" betekent: we zijn al aan het lossen (onder het gas
  -- waar hij normaal omheen regelt) en hij gaat nog steeds te hard.
  local alAanHetLossen = throttle <= cfg.baseThrottle
  -- En alleen terwijl hij echt dwars staat: remmen zonder hoek zet hem niet dwars,
  -- dat houdt hem alleen op.
  --
  -- De eis "eerst al aan het lossen" is eraf. Uit de meting van iemand die deze baan
  -- wél rijdt: hij staat 28% van de tijd op de rem terwijl hij dwars staat, met gas en
  -- rem maar 5% van de tijd samen. De rem is daar geen laatste redmiddel maar gewoon
  -- gereedschap.
  if overSpeed > cfg.leftFootFrom
     and (state == 'transition' or math.abs(slipDeg) >= cfg.lostSteerFrom) then
    brakeNow = clamp((overSpeed - cfg.leftFootFrom) * cfg.leftFootGain, 0, cfg.maxLeftFoot)
  end
  -- En bij dat wegnemen van het gas een tik rem, om het gewicht naar voren te zetten.
  if state == 'transition' and timer < snapUntil then
    brakeNow = math.max(brakeNow, cfg.snapBrake)
  end

  -- Koppeling normaal met rust laten; de auto regelt hem zelf. Alleen tijdens een
  -- kick midden in de drift pakken we hem even over, en daarna laten we hem nog kort
  -- expliciet los - anders blijft onze laatste waarde eronder hangen.
  local clutchNow, gas = nil, throttle
  if timer < kickUntil then
    clutchNow, gas = 1, cfg.kickThrottle
  elseif timer < kickUntil + 0.3 then
    clutchNow = 0
  end

  -- Harde snelheidsgrens: hierboven gaat het gas eruit en de rem erop, wat de rest ook
  -- vindt.
  if speedKmh > cfg.maxSpeedKmh then
    gas = 0
    brakeNow = math.max(brakeNow, clamp((speedKmh - cfg.maxSpeedKmh) * 0.05, 0.1, 0.6))
  end

  -- Muur vlak voor de glijrichting: gas eruit en remmen, wat de lijn ook zegt. Een
  -- drift die eindigt tegen een container is geen drift.
  if clearTravel < cfg.travelStopFrom and speedKmh > 10 then
    gas = cfg.minDriftThrottle
    brakeNow = math.max(brakeNow, clamp(1 - clearTravel / cfg.travelStopFrom, 0.2, 0.8))
    lastStatus = string.format('muur op %.0f m, afremmen', clearTravel)
  end

  -- Niet op allebei tegelijk staan: wat het gas pakt, mag de rem niet meer hebben.
  brakeNow = math.min(brakeNow, math.max(cfg.pedalBudget - gas, 0))
  lastBrake = brakeNow

  drive(steer, gas, brakeNow, handbrake, clutchNow)

  if M.debug and timer - lastDebug > 0.5 then
    lastDebug = timer
    log('D', 'pitcrewDriftAi', string.format('%s stuur=%.2f gas=%.2f koersfout=%.0f',
      lastStatus, steer, throttle, math.deg(headingError)))
  end
end

--- Wat er om hem heen staat, als tekst. Om een plek voor de figuur te kiezen.
local function scan()
  local pos = obj:getPosition()
  local nearest, deg, list = scanAround(pos.x, pos.y, pos.z, cfg.scanRange)
  local parts = {}
  local n = math.floor(cfg.scanRays)
  for i = 1, n do
    parts[i] = string.format('%d:%.0f', math.floor((i - 1) * 360 / n), list[i])
  end
  return string.format('dichtstbij %.0f m op %.0f graden | %s', nearest, deg,
    table.concat(parts, ' '))
end

--- Meetschrift aan- of uitzetten en leeggooien.
local function traceOn(on)
  trace.on = on ~= false
  trace.n, trace.t, trace.rows = 0, 0, {}
  return trace.on and 'meetschrift aan' or 'meetschrift uit'
end

--- Alles in een keer ophalen, als regels tekst.
local function traceDump(from)
  local out, a = {}, math.max(1, math.floor(tonumber(from) or 1))
  for i = a, math.min(trace.n, a + 199) do
    out[#out + 1] = trace.rows[i]
  end
  local nl = string.char(10)
  return tostring(trace.n) .. nl .. table.concat(out, nl)
end

local function status()
  if state == 'off' then return state .. ': ' .. lastStatus end
  if rt.on then
    return state .. ': ' .. lastStatus ..
      string.format(' | route punt %d/%d, ronde %d, %.1f m naast | %s, %.0f%% op de baan | schade %.0f',
        rt.at, rt.n, rt.laps, rt.off,
        SURF.naam[ondergrond] or tostring(ondergrond), opBaan * 100, schade)
  end
  local counter = eg.on
    and string.format(' | acht %d, rondje %d (+%.0f)', lap.eights, lap.loops, lap.sweep)
    or string.format(' | rondjes %d (+%.0f)', lap.loops, lap.sweep)
  if st.after > 0 then
    counter = counter .. (st.done and ' [stap 2]' or ' [stap 1]')
  end
  return state .. ': ' .. lastStatus .. counter
end

M.update = update
-- updateGFX moet vanaf het laden een echte functie zijn en blijven. BeamNG bouwt per
-- hook een lijst met functiewaarden (common/extensions.lua) en slaat daarbij alles
-- over dat op dat moment nop is; die lijst wordt daarna niet meer nagelopen. Zetten
-- we hem pas later goed, dan wordt hij dus nooit aangeroepen. Vandaar: altijd echt,
-- en meteen terug als de regelaar uit staat.
M.updateGFX = update
M.startCircle = startCircle
M.startCircleHere = startCircleHere
M.startEightHere = startEightHere
M.startRoute = startRoute
M.trail = trail
M.follow = follow
M.beginTransition = beginTransition
M.pull = pull
M.stop = stop
M.setConfig = setConfig
M.setStage = setStage
M.scan = scan
M.traceOn = traceOn
M.traceDump = traceDump
M.setSigns = setSigns
M.status = status
M.debug = false

return M
