//! Port of `Coaching/CornerNameCatalog.cs` and `CornerNameCatalog.Curated.cs`.

use super::text;

/// Real corner names per circuit, with where they lie in the lap (metres). Generated from the corner list of the
/// server (Server/track_coordinate_import.py, CREWCHIEF_CORNERS), so the names work offline and without an account.
/// The distances count from the start line of the source, which is not always that of the game (AMS2 Spa: 709 m
/// further on); `TrackCornerMap::apply_names` finds that offset itself. Numbered entries ("Turn 9") are left out.
pub struct CornerNameCatalog;

/// A corner name with where it starts and ends in the lap (metres).
pub type NamedStretch = (&'static str, f32, f32);

#[rustfmt::skip]
const TRACKS: &[(&str, &[NamedStretch])] = &[
    ("Bathurst", &[("Hell Corner", 380.0, 480.0), ("Griffins Bend", 680.0, 780.0), ("The Cutting", 1100.0, 1300.0), ("Sulman Park", 1600.0, 1800.0), ("McPhillamy Park", 2200.0, 2400.0), ("Skyline", 2700.0, 2900.0), ("The Esses", 3200.0, 3500.0), ("The Dipper", 3600.0, 3800.0), ("Forrest Elbow", 4200.0, 4400.0), ("The Chase", 5400.0, 5700.0), ("Murray's Corner", 6000.0, 6200.0)]),
    ("Brands Hatch", &[("Paddock Hill Bend", 350.0, 550.0), ("Druids", 750.0, 900.0), ("Graham Hill Bend", 1050.0, 1200.0), ("Surtees", 1450.0, 1550.0), ("Clearways", 1700.0, 1900.0)]),
    ("Hockenheimring", &[("Nordkurve", 350.0, 550.0), ("Spitzkehre", 1700.0, 1900.0), ("Parabolika", 2500.0, 2700.0), ("Sachs", 3100.0, 3300.0), ("Sudkurve", 3400.0, 3600.0)]),
    ("Spa-Francorchamps", &[("La Source", 6510.0, 6590.0), ("Eau Rouge", 190.0, 390.0), ("Raidillon", 430.0, 550.0), ("Kemmel", 760.0, 890.0), ("Les Combes", 1530.0, 1710.0), ("Bruxelles", 2110.0, 2220.0), ("Pouhon", 2910.0, 3310.0), ("Campus", 3780.0, 3930.0), ("Stavelot", 4050.0, 4400.0), ("Blanchimont", 5280.0, 5440.0), ("The Chicane", 5880.0, 6010.0)]),
    ("Donington Park", &[("Redgate", 250.0, 400.0), ("Hollywood", 500.0, 650.0), ("Craner Curves", 700.0, 1000.0), ("Old Hairpin", 1100.0, 1300.0), ("McLeans", 1800.0, 1950.0), ("Coppice", 2050.0, 2200.0), ("Goddards", 3200.0, 3400.0), ("Fogarty's", 3500.0, 3650.0)]),
    ("Imola", &[("Tamburello", 400.0, 700.0), ("Villeneuve", 800.0, 1000.0), ("Tosa", 1200.0, 1400.0), ("Piratella", 1800.0, 2000.0), ("Acque Minerali", 2200.0, 2500.0), ("Variante Alta", 2700.0, 2900.0), ("Rivazza 1", 3600.0, 3800.0), ("Rivazza 2", 3900.0, 4100.0)]),
    ("Laguna Seca", &[("Andretti Hairpin", 160.0, 350.0), ("Rahal Straight End", 1600.0, 1750.0), ("The Corkscrew", 1900.0, 2100.0), ("Rainey Curve", 2200.0, 2400.0)]),
    ("Monza", &[("Prima Variante", 350.0, 550.0), ("Curva Biassono", 700.0, 900.0), ("Seconda Variante", 1300.0, 1550.0), ("Curva Grande", 1700.0, 2100.0), ("Lesmo 1", 2400.0, 2600.0), ("Lesmo 2", 2700.0, 2900.0), ("Ascari", 3700.0, 4000.0)]),
    ("Nurburgring", &[("Mercedes Arena", 2100.0, 2500.0), ("Veedol Chicane", 4600.0, 4800.0)]),
    ("Silverstone", &[("Copse", 500.0, 700.0), ("Maggotts", 1100.0, 1300.0), ("Becketts", 1400.0, 1600.0), ("Chapel", 1700.0, 1900.0)]),
    ("Le Mans", &[("Dunlop Chicane", 700.0, 1000.0), ("Esses", 1200.0, 1600.0), ("Tertre Rouge", 1800.0, 2100.0), ("Mulsanne Chicane 1", 4000.0, 4300.0), ("Mulsanne Chicane 2", 5500.0, 5800.0), ("Mulsanne Corner", 7200.0, 7600.0), ("Indianapolis", 8200.0, 8500.0), ("Arnage", 8800.0, 9100.0), ("Porsche Curves", 10000.0, 10800.0), ("Ford Chicane", 11400.0, 11700.0), ("Raccordement", 12200.0, 12500.0), ("Virage du Karting", 12700.0, 12900.0)]),
    ("Cadwell Park", &[("Coppice", 150.0, 300.0), ("Chris Curve", 350.0, 450.0), ("Park Straight End", 750.0, 900.0), ("Park", 950.0, 1100.0), ("Charlies", 1200.0, 1400.0), ("Barn", 1700.0, 1900.0), ("Mountain", 2000.0, 2200.0), ("Hall Bends", 2300.0, 2500.0), ("The Hairpin", 2800.0, 3000.0), ("Mansfield", 3100.0, 3300.0), ("Club Chicane", 3400.0, 3600.0), ("Goddards", 3700.0, 3900.0)]),
    ("Snetterton", &[("Riches", 300.0, 500.0), ("Montreal", 600.0, 800.0), ("Palmer", 1000.0, 1200.0), ("Agostini", 1400.0, 1600.0), ("Hamilton", 1800.0, 2000.0), ("Oggies", 2200.0, 2400.0), ("Bomb Hole", 2600.0, 2800.0), ("Coram", 3000.0, 3200.0), ("Murrays", 3400.0, 3600.0), ("Nelson", 3800.0, 4000.0), ("Brundle", 4200.0, 4400.0), ("Williams", 4600.0, 4800.0)]),
    ("Oulton Park", &[("Old Hall", 200.0, 400.0), ("Dentons", 500.0, 650.0), ("Cascades", 700.0, 900.0), ("Island Bend", 1000.0, 1200.0), ("Shell Oils", 1300.0, 1500.0), ("Knickerbrook", 1600.0, 1800.0), ("Druids", 1900.0, 2100.0), ("Lodge", 2200.0, 2400.0), ("Deer Leap", 2500.0, 2700.0), ("Hislops", 2900.0, 3100.0)]),
    ("Azure Circuit", &[("Sainte Devote", 200.0, 350.0), ("Casino Square", 700.0, 900.0), ("Mirabeau", 950.0, 1100.0), ("Grand Hotel Hairpin", 1150.0, 1350.0), ("Portier", 1450.0, 1600.0), ("Tunnel", 1650.0, 1900.0), ("Nouvelle Chicane", 1950.0, 2200.0), ("Tabac", 2350.0, 2550.0), ("Swimming Pool", 2600.0, 2850.0), ("La Rascasse", 2900.0, 3100.0), ("Anthony Noghes", 3150.0, 3300.0)]),
    ("Adelaide", &[("Senna Chicane Entry", 150.0, 250.0), ("Senna Chicane Mid", 280.0, 380.0), ("Senna Chicane Exit", 400.0, 520.0), ("Wakefield Corner", 680.0, 830.0), ("East Terrace Turn", 1000.0, 1150.0), ("Hutt Street Hairpin", 1250.0, 1420.0), ("East Terrace Right", 1520.0, 1670.0), ("Foster's Corner", 1800.0, 1980.0), ("Stag Turn", 2080.0, 2230.0), ("Banana Bend", 2330.0, 2480.0), ("Brewery Bend", 2560.0, 2720.0), ("Rundle Road Turn", 2820.0, 2960.0), ("Jones Chicane", 3050.0, 3180.0), ("Brabham Straight Entry", 3250.0, 3380.0), ("Flinders Turn", 3440.0, 3560.0), ("Final Turn", 3600.0, 3720.0)]),
    ("Barcelona", &[("Elf", 150.0, 300.0), ("Renault", 550.0, 720.0), ("Repsol", 750.0, 880.0), ("Seat", 950.0, 1100.0), ("Wurth Entry", 1350.0, 1480.0), ("Wurth Exit", 1480.0, 1580.0), ("Campsa", 1750.0, 1900.0), ("La Caixa", 2500.0, 2700.0), ("Banc Sabadell", 3100.0, 3300.0), ("Europcar", 3600.0, 3800.0), ("New Holland Entry", 4000.0, 4150.0), ("Pedrosa Chicane Entry", 4200.0, 4350.0), ("Pedrosa Chicane Exit", 4380.0, 4500.0)]),
    ("Buenos Aires", &[("Confiteria", 550.0, 700.0), ("Reutemann Entry", 850.0, 1000.0), ("Reutemann Mid", 1000.0, 1130.0), ("Reutemann Exit", 1150.0, 1300.0), ("S de Senna Entry", 1600.0, 1780.0), ("S de Senna Exit", 1800.0, 1980.0), ("Ascari", 2100.0, 2300.0), ("Mixtos", 2600.0, 2800.0), ("Ombu", 2900.0, 3100.0), ("Horquilla", 3500.0, 3700.0)]),
    ("Daytona", &[("International Horseshoe", 700.0, 950.0), ("Infield Exit", 1600.0, 1800.0), ("NASCAR Turn 1", 2400.0, 2700.0), ("NASCAR Turn 2", 3000.0, 3350.0), ("Bus Stop Entry", 4100.0, 4250.0), ("Bus Stop Mid", 4250.0, 4380.0), ("Bus Stop Exit", 4400.0, 4520.0), ("NASCAR Turn 4", 5100.0, 5400.0)]),
    ("Fontana", &[("Oval Turn 1", 3150.0, 3400.0), ("Oval Turn 2", 3550.0, 3800.0)]),
    ("Indianapolis", &[("Mickey", 2300.0, 2480.0), ("Mouse", 2480.0, 2620.0), ("Snake Pit", 3200.0, 3400.0)]),
    ("Interlagos", &[("S do Senna Entry", 100.0, 250.0), ("S do Senna Exit", 250.0, 400.0), ("Curva do Sol", 450.0, 620.0), ("Descida do Lago Entry", 1100.0, 1300.0), ("Descida do Lago Exit", 1300.0, 1480.0), ("Ferradura Entry", 1600.0, 1780.0), ("Ferradura Exit", 1800.0, 1980.0), ("Laranjinha", 2000.0, 2180.0), ("Pinheirinho", 2250.0, 2420.0), ("Bico de Pato", 2450.0, 2620.0), ("Mergulho", 2700.0, 2900.0), ("Juncao", 3000.0, 3200.0), ("Subida dos Boxes", 3400.0, 3580.0), ("Arquibancadas", 3800.0, 3980.0)]),
    ("Jerez", &[("Expo 92", 150.0, 300.0), ("Michelin", 350.0, 480.0), ("Sito Pons", 1100.0, 1350.0), ("Pedrosa", 1600.0, 1800.0), ("Senna Chicane", 2000.0, 2200.0), ("Aspar", 2300.0, 2480.0), ("Alex Criville", 2700.0, 2900.0), ("Peluqui", 3000.0, 3180.0), ("Ferrari", 3300.0, 3480.0), ("Angel Nieto", 3600.0, 3800.0), ("Lorenzo", 4000.0, 4200.0)]),
    // Kansai: measured on the AMS2 corner map from real laps (15 Oct 2026); the estimates were 200-400 m early and had 200R
    // before the Hairpin, so names fell on the wrong corners.
    ("Kansai", &[("First Curve", 300.0, 520.0), ("Second Curve", 520.0, 690.0), ("S Curves Entry", 706.0, 866.0), ("S Curves Mid", 874.0, 1010.0), ("S Curves Late", 1018.0, 1166.0), ("S Curves Exit", 1176.0, 1372.0), ("Dunlop Curve", 1378.0, 1874.0), ("Degner 1", 1940.0, 2056.0), ("Degner 2", 2098.0, 2238.0), ("Hairpin", 2560.0, 2698.0), ("200R", 2752.0, 3398.0), ("Spoon Entry", 3430.0, 3620.0), ("Spoon Exit", 3620.0, 3810.0), ("130R", 4612.0, 4876.0), ("Casio Triangle Entry", 5032.0, 5134.0), ("Casio Triangle Exit", 5136.0, 5194.0), ("Final Corner", 5202.0, 5452.0)]),
    ("Kyalami", &[("The Kink", 150.0, 300.0), ("Crowthorne", 400.0, 600.0), ("Jukskei Sweep Entry", 700.0, 900.0), ("Jukskei Sweep Mid", 900.0, 1080.0), ("Jukskei Sweep Exit", 1100.0, 1280.0), ("Barbeque Bend", 1400.0, 1580.0), ("Sunset", 1800.0, 2000.0), ("Clubhouse", 2100.0, 2300.0), ("The Esses", 2400.0, 2600.0), ("Leeukop", 2700.0, 2900.0), ("Mineshaft", 3000.0, 3180.0), ("The Crocodiles", 3200.0, 3400.0), ("Cheetah", 3500.0, 3680.0), ("Ingwe", 3800.0, 3980.0)]),
    ("Long Beach", &[("Fountain Entry", 500.0, 630.0), ("Fountain Exit", 650.0, 780.0), ("The Hairpin", 2780.0, 2960.0)]),
    ("Montreal", &[("Virage Senna Entry", 150.0, 280.0), ("Virage Senna Exit", 300.0, 420.0), ("Chicane Entry", 1580.0, 1720.0), ("Chicane Exit", 1730.0, 1860.0), ("L'Epingle", 2000.0, 2200.0), ("Wall of Champions Entry", 3850.0, 4020.0), ("Wall of Champions Exit", 4050.0, 4180.0)]),
    ("Mosport", &[("Moss Corner", 600.0, 800.0), ("Quebec Corner", 1000.0, 1200.0), ("Moss Hairpin Entry", 1530.0, 1680.0), ("Moss Hairpin Exit", 1700.0, 1830.0), ("Esses Entry", 3000.0, 3200.0), ("Esses Exit", 3220.0, 3400.0), ("White Corner", 3600.0, 3800.0)]),
    ("Nurburgring Nordschleife", &[("Antoniusbuche", 250.0, 450.0), ("Hatzenbach", 1100.0, 1400.0), ("Flugplatz", 2100.0, 2400.0), ("Schwedenkreuz", 2700.0, 2950.0), ("Aremberg", 3400.0, 3650.0), ("Fuchsrohre", 4200.0, 4500.0), ("Adenauer Forst", 4900.0, 5200.0), ("Metzgesfeld", 5700.0, 5950.0), ("Kallenhard", 6200.0, 6450.0), ("Wehrseifen", 6900.0, 7200.0), ("Breidscheid", 7400.0, 7650.0), ("Ex-Muhle", 7900.0, 8100.0), ("Bergwerk", 8600.0, 8900.0), ("Kesselchen", 9400.0, 9650.0), ("Klostertal", 10100.0, 10400.0), ("Hohe Acht", 11300.0, 11600.0), ("Karussell", 12000.0, 12400.0), ("Pflanzgarten", 13800.0, 14200.0), ("Stefan Bellof S", 14600.0, 14950.0), ("Schwalbenschwanz", 15300.0, 15650.0), ("Brunnchen", 16000.0, 16350.0), ("Eiskurve", 16700.0, 16950.0), ("Kleines Karussell", 17300.0, 17600.0), ("Galgenkopf", 18000.0, 18300.0), ("Dottinger Hohe", 18600.0, 18900.0)]),
    ("Road Atlanta", &[("Esses Entry", 620.0, 780.0), ("Esses Mid", 800.0, 960.0), ("Esses Exit", 1000.0, 1180.0), ("Turn 10a", 2700.0, 2880.0), ("Turn 10b", 2900.0, 3050.0)]),
    ("Sebring", &[("Kristensen Corner", 600.0, 800.0), ("Big Bend", 1500.0, 1750.0), ("The Hairpin", 2100.0, 2350.0), ("Bishop Bend", 4000.0, 4200.0), ("Gendebien Entry", 4600.0, 4800.0), ("Gendebien Exit", 4800.0, 4980.0), ("Sunset Bend", 5400.0, 5650.0)]),
    ("Virginia", &[("Snake Entry", 850.0, 1020.0), ("Snake Mid", 1100.0, 1300.0), ("Snake Late", 1350.0, 1550.0), ("Snake Exit", 1600.0, 1800.0), ("Climbing Esses Entry", 1900.0, 2100.0), ("Climbing Esses Mid", 2150.0, 2350.0), ("Climbing Esses Exit", 2400.0, 2580.0), ("South Bend", 2600.0, 2800.0), ("Oak Tree", 2900.0, 3100.0), ("NASCAR Bend", 3400.0, 3600.0), ("Hog Pen", 3800.0, 4000.0), ("Roller Coaster", 4200.0, 4500.0), ("Final Turn", 4900.0, 5100.0)]),
    ("Watkins Glen", &[("The 90", 250.0, 430.0), ("Esses Entry", 550.0, 720.0), ("Esses Mid", 750.0, 900.0), ("Esses Exit", 950.0, 1120.0), ("Inner Loop Entry", 1700.0, 1850.0), ("Inner Loop Mid", 1860.0, 1980.0), ("Inner Loop Late", 1980.0, 2080.0), ("Inner Loop Exit", 2080.0, 2200.0), ("Carousel", 2700.0, 2950.0), ("Toe of the Boot", 3500.0, 3720.0)]),
    ("Ascurra", &[("Curva do Morro", 80.0, 180.0), ("Curva da Descida", 520.0, 620.0), ("Esse", 830.0, 960.0)]),
    ("Brasilia", &[("Curva do Lago", 200.0, 400.0), ("Esse do Senna", 1500.0, 1750.0), ("Pinheirinho", 3000.0, 3250.0), ("Curva do Sol", 4200.0, 4450.0)]),
    ("Campo Grande", &[("Curva da Prefeitura", 120.0, 280.0), ("Retao", 1050.0, 1220.0), ("Curva do Parque", 2100.0, 2280.0), ("Horquilla", 2880.0, 3080.0)]),
    ("Cascais", &[("Curva do Mar", 120.0, 260.0), ("Cascais Centro", 750.0, 920.0), ("Praia Chicane", 1450.0, 1620.0), ("Baluarte", 2200.0, 2380.0)]),
    ("Cascavel", &[("Curva 1", 180.0, 350.0), ("Esse do Lago", 780.0, 980.0), ("Curva da Barragem", 1450.0, 1650.0), ("Curvao", 2150.0, 2400.0)]),
    ("Cordoba", &[("Horquilla Central", 900.0, 1100.0), ("Curva del Parque", 2650.0, 2850.0)]),
    ("Curitiba", &[("Curva do Sol", 150.0, 320.0), ("Esse Senna", 700.0, 920.0), ("Pinheirinho", 1500.0, 1700.0), ("Baciao", 2050.0, 2250.0), ("Curva da Lagoa", 2650.0, 2850.0), ("Retao dos Boxes", 3300.0, 3520.0)]),
    ("Curvelo", &[("Curva 1", 120.0, 260.0), ("Curva do Morro", 820.0, 1000.0), ("Esse", 1320.0, 1520.0), ("Curvao Final", 2150.0, 2380.0)]),
    ("Foz", &[("Curva das Cataratas", 120.0, 280.0), ("Retao Principal", 820.0, 1000.0), ("Curva da Ponte", 1620.0, 1800.0), ("Chicane", 2420.0, 2600.0)]),
    ("Goiania", &[("Curva do Sol", 170.0, 350.0), ("Curva da Sombra", 1400.0, 1620.0), ("Esse do Cafe", 2100.0, 2350.0)]),
    ("Granja Viana", &[("Esse", 310.0, 380.0), ("Hairpin", 680.0, 750.0), ("Curva do Lago", 960.0, 1020.0)]),
    ("Guapore", &[("Curva 1", 150.0, 310.0), ("Curva do Morro", 980.0, 1170.0), ("Esse", 1850.0, 2080.0)]),
    ("Ibarra", &[("Horquilla", 1350.0, 1530.0), ("Curva del Lago", 2370.0, 2550.0)]),
    ("Jacarepagua", &[("Curva do Sol", 220.0, 440.0), ("Esse do Cafe", 1000.0, 1280.0), ("Curva Norte", 2500.0, 2750.0), ("Molykote", 3350.0, 3600.0), ("Vitoria", 4300.0, 4550.0)]),
    ("Londrina", &[("Curva 1", 170.0, 330.0), ("Esse", 1050.0, 1270.0), ("Curva do Cafe", 2000.0, 2220.0), ("Ultima Curva", 2750.0, 2980.0)]),
    ("Ortona", &[("Castello", 100.0, 250.0), ("Porto", 780.0, 950.0), ("Lungomare", 1520.0, 1700.0), ("Municipio", 2200.0, 2380.0)]),
    ("Salvador", &[("Curva do Farol", 100.0, 240.0), ("Curva da Praia", 920.0, 1080.0), ("Chicane", 1570.0, 1740.0), ("Curva do Porto", 2250.0, 2430.0), ("Horquilla", 2700.0, 2880.0)]),
    ("Santa Cruz do Sul", &[("Curva do Centro", 770.0, 940.0), ("Chicane", 1460.0, 1630.0), ("Curva da Prefeitura", 2150.0, 2340.0), ("Horquilla Final", 2850.0, 3050.0)]),
    ("Taruma", &[("Largada", 150.0, 310.0), ("Curva do S", 700.0, 900.0), ("Curva da Bacalhoada", 1300.0, 1520.0), ("Morro", 1920.0, 2120.0), ("Curva do Lago", 2250.0, 2450.0), ("Curva Final", 2850.0, 3020.0)]),
    ("Velo Citta", &[("S do Lago", 660.0, 870.0), ("Curva do Cafe", 1250.0, 1450.0), ("Pinheirinho", 2360.0, 2570.0), ("Curva Final", 3230.0, 3420.0)]),
    ("Velopark", &[("S de Senna", 630.0, 850.0), ("Curva do Lago", 1200.0, 1400.0), ("Horquilla", 2300.0, 2500.0), ("Curva Final", 2850.0, 3000.0)]),
    ("Buskerud", &[("Hairpin", 60.0, 150.0), ("Gravel Entry", 360.0, 460.0), ("Joker Split", 760.0, 850.0), ("Final Hairpin", 1120.0, 1210.0)]),
    ("Speedland", &[("Joker Split", 290.0, 380.0), ("Gravel Section", 540.0, 630.0), ("Hairpin", 780.0, 870.0), ("Final Turn", 1120.0, 1190.0)]),
    ("Tykki", &[("Start Turn", 50.0, 120.0), ("Gravel Entry", 300.0, 400.0), ("Joker Split", 430.0, 520.0), ("Hairpin", 680.0, 770.0), ("Final Corner", 960.0, 1060.0)]),
];

/// Corner names placed by hand on the game's own lap distance (metres from its start line), checked against the corner
/// maps built from real laps (1 October 2026). For these layouts the generic list fitted badly: at Brands Hatch it put
/// Paddock Hill Bend on the GP loop, at Laguna Seca the Andretti Hairpin one corner late, at the Nürburgring the
/// Mercedes-Arena on the Dunlop-Kehre. Corners without a commonly used name stay "turn n".
/// No articles in the names ("Bus Stop", not "the Bus Stop"): they are spoken in every language.
///
/// Per layout: the game, the track and the variation as the game names them, and the names with their place.
#[rustfmt::skip]
const PLACED: &[(&str, &str, &str, &[(&str, f32)])] = &[
    ("Automobilista 2", "SpaFrancorchamps", "Spa_Francorchamps_2022", &[
        ("La Source", 266.0), ("Eau Rouge", 882.0), ("Raidillon", 1034.0), ("Les Combes", 2290.0), ("Les Combes", 2408.0),
        ("Malmedy", 2558.0), ("Rivage", 2948.0), ("Pouhon", 3670.0), ("Fagnes", 4412.0), ("Fagnes", 4530.0), ("Campus", 4830.0),
        ("Stavelot", 5022.0), ("Blanchimont", 5832.0), ("Blanchimont", 6064.0), ("Bus Stop", 6634.0), ("Bus Stop", 6684.0),
    ]),
    ("Automobilista 2", "BrandsHatch", "BrandsHatch_GP", &[
        ("Paddock Hill Bend", 254.0), ("Druids", 614.0), ("Graham Hill Bend", 830.0), ("Surtees", 1244.0), ("Hawthorn Bend", 2039.0),
        ("Westfield Bend", 2359.0), ("Sheene Curve", 2718.0), ("Stirlings", 2984.0), ("Clearways", 3537.0),
    ]),
    ("Automobilista 2", "ImolaAMS2", "Imola_GP_2018", &[
        ("Tamburello", 453.0), ("Tamburello", 552.0), ("Tamburello", 676.0), ("Villeneuve", 1086.0), ("Villeneuve", 1202.0),
        ("Tosa", 1490.0), ("Piratella", 2190.0), ("Acque Minerali", 2553.0), ("Acque Minerali", 2721.0),
        ("Variante Alta", 3113.0), ("Variante Alta", 3184.0), ("Rivazza", 3986.0),
    ]),
    ("Automobilista 2", "Laguna_Seca", "Laguna_Seca_2020", &[
        ("Andretti Hairpin", 556.0), ("Corkscrew", 2531.0), ("Corkscrew", 2624.0), ("Rainey Curve", 2808.0),
    ]),
    ("Automobilista 2", "Daytona", "Daytona_Road_Course", &[
        ("International Horseshoe", 417.0), ("West Horseshoe", 1765.0), ("NASCAR 1", 2614.0), ("Bus Stop", 3818.0),
        ("Bus Stop", 3939.0), ("Bus Stop", 4086.0), ("NASCAR 3", 4659.0),
    ]),
    ("Automobilista 2", "Nurburgring_2025", "Nurb_GP_2025", &[
        ("Haug-Haken", 643.0), ("Mercedes-Arena", 936.0), ("Dunlop-Kehre", 2467.0), ("Schumacher-S", 2850.0),
        ("Schumacher-S", 3019.0), ("NGK-Schikane", 4499.0), ("NGK-Schikane", 4575.0), ("Coca-Cola-Kurve", 4858.0),
    ]),
    // Placed on the corner maps of the owner's laps (17 Oct 2026). The generic lists had been fitted at a wrong offset:
    // LMU Spa had Pouhon on La Source and Eau Rouge on Fagnes; AMS2 Monza had Curva Biassono on the first chicane and
    // Seconda Variante on Curva Grande (the generic Monza list has them out of order and no Parabolica).
    ("Le Mans Ultimate", "Circuit de Spa-Francorchamps", "", &[
        ("La Source", 276.0), ("Eau Rouge", 1041.0), ("Raidillon", 1187.0), ("Les Combes", 2284.0), ("Les Combes", 2395.0),
        ("Malmedy", 2529.0), ("Rivage", 2943.0), ("Pouhon", 3837.0), ("Fagnes", 4375.0), ("Fagnes", 4555.0), ("Campus", 4827.0),
        ("Stavelot", 5095.0), ("Blanchimont", 5781.0), ("Blanchimont", 6069.0), ("Bus Stop", 6601.0), ("Bus Stop", 6691.0),
    ]),
    ("Automobilista 2", "Monza", "Monza_2005", &[
        ("Prima Variante", 918.0), ("Prima Variante", 986.0), ("Curva Grande", 1425.0), ("Seconda Variante", 2137.0),
        ("Seconda Variante", 2206.0), ("Lesmo 1", 2562.0), ("Lesmo 2", 2882.0), ("Ascari", 3946.0), ("Ascari", 4054.0),
        ("Ascari", 4164.0), ("Parabolica", 5292.0),
    ]),
    // Only the corners the map shows beyond doubt: the long right after the start, the hairpin, the Motodrom's left
    // and the long right onto the straight.
    ("Automobilista 2", "Hockenheim", "GP", &[
        ("Nordkurve", 269.0), ("Spitzkehre", 2089.0), ("Sachskurve", 3832.0), ("Südkurve", 4182.0),
    ]),
    // AMS2's 24h layout, 25.4 km and 76 corners on the map: only the ones its shape leaves no doubt about. Galgenkopf is
    // the last corner before the 2.8 km straight, the Karussell the one slow 205° left, Klostertal the slow right just
    // before it, Bergwerk the slow right after Lauda-Links, Adenauer Forst the slow left-right, Aremberg the slow right
    // after the 248 km/h left of Schwedenkreuz, Flugplatz the fast right before it. The rest stays "turn n".
    ("Automobilista 2", "Nurburgring_2020", "Nordschleife_2025_24hr", &[
        ("Flugplatz", 6666.0), ("Schwedenkreuz", 7918.0), ("Aremberg", 8195.0), ("Adenauer Forst", 9501.0),
        ("Adenauer Forst", 9615.0), ("Bergwerk", 13259.0), ("Klostertal", 15953.0), ("Karussell", 16362.0), ("Galgenkopf", 21798.0),
    ]),
];

impl CornerNameCatalog {
    /// The names for a track as the game calls it ("SpaFrancorchamps", "ImolaAMS2", "Nurburgring_2025"): the catalogue
    /// entry whose letters are in the game's name (the longest one: "Nurburgring Nordschleife" is not in
    /// "Nurburgring_2025"), or else one that contains the game's name. Empty when the track is not in the catalogue.
    pub fn generic(track: &str) -> &'static [NamedStretch] {
        let key = text::key(track);
        if key.chars().count() < 4 {
            return &[];
        }
        // The longest entry that is in the name, the first of them when two are as long
        let mut in_name: Option<(usize, &'static [NamedStretch])> = None;
        for (name, corners) in TRACKS {
            let entry = text::key(name);
            let length = entry.chars().count();
            if key.contains(&entry) && in_name.map_or(true, |(longest, _)| length > longest) {
                in_name = Some((length, corners));
            }
        }
        if let Some((_, corners)) = in_name {
            return corners;
        }
        // Else the shortest entry the name is in
        let mut around: Option<(usize, &'static [NamedStretch])> = None;
        for (name, corners) in TRACKS {
            let entry = text::key(name);
            let length = entry.chars().count();
            if entry.contains(&key) && around.map_or(true, |(shortest, _)| length < shortest) {
                around = Some((length, corners));
            }
        }
        around.map_or(&[], |(_, corners)| corners)
    }

    /// The names for a track, and whether they are placed on this game's own distances (then they are applied as they
    /// are, without looking for an offset, and they are final: no other list is fitted on the corners left without a
    /// name). Hand-placed names for the layout when there are any, otherwise the generic list for the circuit.
    pub fn names_for(game: &str, track: &str, variation: &str) -> (Vec<(String, f32, f32)>, bool) {
        let wanted = placed_key(game, track, variation);
        if let Some((_, _, _, placed)) = PLACED.iter().find(|(g, t, v, _)| placed_key(g, t, v) == wanted) {
            return (placed.iter().map(|&(name, at)| (name.to_string(), at, at)).collect(), true);
        }
        // A Nordschleife layout is not the GP circuit of the same name: AMS2's 24h layout ("Nurburgring_2020",
        // "Nordschleife_2025_24hr") got the GP list, Mercedes Arena and Veedol Chicane on two corners of the
        // Nordschleife. The generic Nordschleife list is no better: with 60+ corners in 25 km any list "fits"
        // somewhere (at offset 0 it put Hatzenbach on the GP part and Döttinger Höhe, a straight, on a right-hander).
        // No names until they are placed by hand. Exact (final) as well, so the app does not fit the server's list on
        // it either.
        if text::key(variation).contains("nordschleife") || text::key(track).contains("nordschleife") {
            return (Vec::new(), true);
        }
        (Self::generic(track).iter().map(|&(name, start, end)| (name.to_string(), start, end)).collect(), false)
    }
}

fn placed_key(game: &str, track: &str, variation: &str) -> String {
    format!("{}|{}|{}", text::key(game), text::key(track), text::key(variation))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_catalogue_is_the_csharp_one() {
        assert_eq!(TRACKS.len(), 57);
        assert_eq!(TRACKS.iter().map(|t| t.1.len()).sum::<usize>(), 402);
        assert_eq!(TRACKS[0].0, "Bathurst");
        assert_eq!(TRACKS[0].1[0], ("Hell Corner", 380.0, 480.0));
        assert_eq!(TRACKS[56].0, "Tykki");
        assert_eq!(TRACKS[56].1[4], ("Final Corner", 960.0, 1060.0));
        assert_eq!(PLACED.len(), 10);
        assert_eq!(PLACED.iter().map(|p| p.3.len()).sum::<usize>(), 96);
        // Every stretch runs forward, every hand-placed list in the order driven
        for (track, corners) in TRACKS {
            assert!(corners.iter().all(|c| c.2 > c.1 && !c.0.is_empty()), "{track}");
        }
        for (_, track, _, placed) in PLACED {
            assert!(placed.windows(2).all(|w| w[1].1 > w[0].1), "{track}");
        }
    }

    #[test]
    fn a_track_is_found_by_the_letters_of_the_games_name() {
        assert_eq!(CornerNameCatalog::generic("SpaFrancorchamps")[0].0, "La Source");
        assert_eq!(CornerNameCatalog::generic("ImolaAMS2")[0].0, "Tamburello");
        assert_eq!(CornerNameCatalog::generic("Nurburgring_2025")[0].0, "Mercedes Arena", "not the Nordschleife's list");
        assert_eq!(CornerNameCatalog::generic("Nürburgring Nordschleife 24h")[0].0, "Antoniusbuche", "the longest entry in the name");
        assert_eq!(CornerNameCatalog::generic("Nurburgring Nords")[0].0, "Mercedes Arena");
        assert_eq!(CornerNameCatalog::generic("Brands")[0].0, "Paddock Hill Bend", "an entry that contains the name");
        assert_eq!(CornerNameCatalog::generic("Indianapolis")[0].0, "Mickey");
        assert!(CornerNameCatalog::generic("Spa").is_empty(), "three letters say too little");
        assert!(CornerNameCatalog::generic("Tsukuba").is_empty());
    }

    #[test]
    fn hand_placed_names_go_before_the_generic_list() {
        let (names, exact) = CornerNameCatalog::names_for("Automobilista 2", "SpaFrancorchamps", "Spa_Francorchamps_2022");
        assert!(exact);
        assert_eq!(names.len(), 16);
        assert_eq!(names[0], ("La Source".to_string(), 266.0, 266.0));
        assert_eq!(names[15], ("Bus Stop".to_string(), 6684.0, 6684.0));
        // Whatever the capitals and the marks in the names
        assert!(CornerNameCatalog::names_for("automobilista2", "spa francorchamps", "SPA-FRANCORCHAMPS 2022").1);
        let (lmu, exact) = CornerNameCatalog::names_for("Le Mans Ultimate", "Circuit de Spa-Francorchamps", "");
        assert!(exact && lmu[7] == ("Pouhon".to_string(), 3837.0, 3837.0));
        // Another game's Spa gets the generic list, to be fitted
        let (generic, exact) = CornerNameCatalog::names_for("Assetto Corsa", "spa", "");
        assert!(!exact && generic.is_empty());
        let (generic, exact) = CornerNameCatalog::names_for("RaceRoom", "Spa-Francorchamps", "Grand Prix");
        assert!(!exact && generic.len() == 11 && generic[0] == ("La Source".to_string(), 6510.0, 6590.0));
        // The Nordschleife: its hand-placed 24h layout, and no names at all for any other layout of it
        let (placed, exact) = CornerNameCatalog::names_for("Automobilista 2", "Nurburgring_2020", "Nordschleife_2025_24hr");
        assert!(exact && placed.len() == 9 && placed[8].0 == "Galgenkopf");
        assert_eq!(CornerNameCatalog::names_for("Automobilista 2", "Nurburgring_2020", "Nordschleife_2020"), (Vec::new(), true));
        assert_eq!(CornerNameCatalog::names_for("Assetto Corsa", "ks_nordschleife", "touristenfahrten"), (Vec::new(), true));
        assert_eq!(CornerNameCatalog::names_for("Automobilista 2", "Hockenheim", "GP").0[3].0, "Südkurve");
    }
}