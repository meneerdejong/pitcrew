namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// Real corner names per circuit, with where they lie in the lap (metres). Generated from the corner list of the server
/// (Server/track_coordinate_import.py, CREWCHIEF_CORNERS), so the names work offline and without an account. The
/// distances count from the start line of the source, which is not always that of the game (AMS2 Spa: 709 m further on);
/// <see cref="TrackCornerMap.ApplyNames"/> finds that offset itself. Numbered entries ("Turn 9") are left out.
/// </summary>
public static partial class CornerNameCatalog
{
    private static readonly Dictionary<string, (string Name, float StartM, float EndM)[]> Tracks = new()
    {
        ["Bathurst"] = new[] { ("Hell Corner", 380f, 480f), ("Griffins Bend", 680f, 780f), ("The Cutting", 1100f, 1300f), ("Sulman Park", 1600f, 1800f), ("McPhillamy Park", 2200f, 2400f), ("Skyline", 2700f, 2900f), ("The Esses", 3200f, 3500f), ("The Dipper", 3600f, 3800f), ("Forrest Elbow", 4200f, 4400f), ("The Chase", 5400f, 5700f), ("Murray's Corner", 6000f, 6200f) },
        ["Brands Hatch"] = new[] { ("Paddock Hill Bend", 350f, 550f), ("Druids", 750f, 900f), ("Graham Hill Bend", 1050f, 1200f), ("Surtees", 1450f, 1550f), ("Clearways", 1700f, 1900f) },
        ["Hockenheimring"] = new[] { ("Nordkurve", 350f, 550f), ("Spitzkehre", 1700f, 1900f), ("Parabolika", 2500f, 2700f), ("Sachs", 3100f, 3300f), ("Sudkurve", 3400f, 3600f) },
        ["Spa-Francorchamps"] = new[] { ("La Source", 6510f, 6590f), ("Eau Rouge", 190f, 390f), ("Raidillon", 430f, 550f), ("Kemmel", 760f, 890f), ("Les Combes", 1530f, 1710f), ("Bruxelles", 2110f, 2220f), ("Pouhon", 2910f, 3310f), ("Campus", 3780f, 3930f), ("Stavelot", 4050f, 4400f), ("Blanchimont", 5280f, 5440f), ("The Chicane", 5880f, 6010f) },
        ["Donington Park"] = new[] { ("Redgate", 250f, 400f), ("Hollywood", 500f, 650f), ("Craner Curves", 700f, 1000f), ("Old Hairpin", 1100f, 1300f), ("McLeans", 1800f, 1950f), ("Coppice", 2050f, 2200f), ("Goddards", 3200f, 3400f), ("Fogarty's", 3500f, 3650f) },
        ["Imola"] = new[] { ("Tamburello", 400f, 700f), ("Villeneuve", 800f, 1000f), ("Tosa", 1200f, 1400f), ("Piratella", 1800f, 2000f), ("Acque Minerali", 2200f, 2500f), ("Variante Alta", 2700f, 2900f), ("Rivazza 1", 3600f, 3800f), ("Rivazza 2", 3900f, 4100f) },
        ["Laguna Seca"] = new[] { ("Andretti Hairpin", 160f, 350f), ("Rahal Straight End", 1600f, 1750f), ("The Corkscrew", 1900f, 2100f), ("Rainey Curve", 2200f, 2400f) },
        ["Monza"] = new[] { ("Prima Variante", 350f, 550f), ("Curva Biassono", 700f, 900f), ("Seconda Variante", 1300f, 1550f), ("Curva Grande", 1700f, 2100f), ("Lesmo 1", 2400f, 2600f), ("Lesmo 2", 2700f, 2900f), ("Ascari", 3700f, 4000f) },
        ["Nurburgring"] = new[] { ("Mercedes Arena", 2100f, 2500f), ("Veedol Chicane", 4600f, 4800f) },
        ["Silverstone"] = new[] { ("Copse", 500f, 700f), ("Maggotts", 1100f, 1300f), ("Becketts", 1400f, 1600f), ("Chapel", 1700f, 1900f) },
        ["Le Mans"] = new[] { ("Dunlop Chicane", 700f, 1000f), ("Esses", 1200f, 1600f), ("Tertre Rouge", 1800f, 2100f), ("Mulsanne Chicane 1", 4000f, 4300f), ("Mulsanne Chicane 2", 5500f, 5800f), ("Mulsanne Corner", 7200f, 7600f), ("Indianapolis", 8200f, 8500f), ("Arnage", 8800f, 9100f), ("Porsche Curves", 10000f, 10800f), ("Ford Chicane", 11400f, 11700f), ("Raccordement", 12200f, 12500f), ("Virage du Karting", 12700f, 12900f) },
        ["Cadwell Park"] = new[] { ("Coppice", 150f, 300f), ("Chris Curve", 350f, 450f), ("Park Straight End", 750f, 900f), ("Park", 950f, 1100f), ("Charlies", 1200f, 1400f), ("Barn", 1700f, 1900f), ("Mountain", 2000f, 2200f), ("Hall Bends", 2300f, 2500f), ("The Hairpin", 2800f, 3000f), ("Mansfield", 3100f, 3300f), ("Club Chicane", 3400f, 3600f), ("Goddards", 3700f, 3900f) },
        ["Snetterton"] = new[] { ("Riches", 300f, 500f), ("Montreal", 600f, 800f), ("Palmer", 1000f, 1200f), ("Agostini", 1400f, 1600f), ("Hamilton", 1800f, 2000f), ("Oggies", 2200f, 2400f), ("Bomb Hole", 2600f, 2800f), ("Coram", 3000f, 3200f), ("Murrays", 3400f, 3600f), ("Nelson", 3800f, 4000f), ("Brundle", 4200f, 4400f), ("Williams", 4600f, 4800f) },
        ["Oulton Park"] = new[] { ("Old Hall", 200f, 400f), ("Dentons", 500f, 650f), ("Cascades", 700f, 900f), ("Island Bend", 1000f, 1200f), ("Shell Oils", 1300f, 1500f), ("Knickerbrook", 1600f, 1800f), ("Druids", 1900f, 2100f), ("Lodge", 2200f, 2400f), ("Deer Leap", 2500f, 2700f), ("Hislops", 2900f, 3100f) },
        ["Azure Circuit"] = new[] { ("Sainte Devote", 200f, 350f), ("Casino Square", 700f, 900f), ("Mirabeau", 950f, 1100f), ("Grand Hotel Hairpin", 1150f, 1350f), ("Portier", 1450f, 1600f), ("Tunnel", 1650f, 1900f), ("Nouvelle Chicane", 1950f, 2200f), ("Tabac", 2350f, 2550f), ("Swimming Pool", 2600f, 2850f), ("La Rascasse", 2900f, 3100f), ("Anthony Noghes", 3150f, 3300f) },
        ["Adelaide"] = new[] { ("Senna Chicane Entry", 150f, 250f), ("Senna Chicane Mid", 280f, 380f), ("Senna Chicane Exit", 400f, 520f), ("Wakefield Corner", 680f, 830f), ("East Terrace Turn", 1000f, 1150f), ("Hutt Street Hairpin", 1250f, 1420f), ("East Terrace Right", 1520f, 1670f), ("Foster's Corner", 1800f, 1980f), ("Stag Turn", 2080f, 2230f), ("Banana Bend", 2330f, 2480f), ("Brewery Bend", 2560f, 2720f), ("Rundle Road Turn", 2820f, 2960f), ("Jones Chicane", 3050f, 3180f), ("Brabham Straight Entry", 3250f, 3380f), ("Flinders Turn", 3440f, 3560f), ("Final Turn", 3600f, 3720f) },
        ["Barcelona"] = new[] { ("Elf", 150f, 300f), ("Renault", 550f, 720f), ("Repsol", 750f, 880f), ("Seat", 950f, 1100f), ("Wurth Entry", 1350f, 1480f), ("Wurth Exit", 1480f, 1580f), ("Campsa", 1750f, 1900f), ("La Caixa", 2500f, 2700f), ("Banc Sabadell", 3100f, 3300f), ("Europcar", 3600f, 3800f), ("New Holland Entry", 4000f, 4150f), ("Pedrosa Chicane Entry", 4200f, 4350f), ("Pedrosa Chicane Exit", 4380f, 4500f) },
        ["Buenos Aires"] = new[] { ("Confiteria", 550f, 700f), ("Reutemann Entry", 850f, 1000f), ("Reutemann Mid", 1000f, 1130f), ("Reutemann Exit", 1150f, 1300f), ("S de Senna Entry", 1600f, 1780f), ("S de Senna Exit", 1800f, 1980f), ("Ascari", 2100f, 2300f), ("Mixtos", 2600f, 2800f), ("Ombu", 2900f, 3100f), ("Horquilla", 3500f, 3700f) },
        ["Daytona"] = new[] { ("International Horseshoe", 700f, 950f), ("Infield Exit", 1600f, 1800f), ("NASCAR Turn 1", 2400f, 2700f), ("NASCAR Turn 2", 3000f, 3350f), ("Bus Stop Entry", 4100f, 4250f), ("Bus Stop Mid", 4250f, 4380f), ("Bus Stop Exit", 4400f, 4520f), ("NASCAR Turn 4", 5100f, 5400f) },
        ["Fontana"] = new[] { ("Oval Turn 1", 3150f, 3400f), ("Oval Turn 2", 3550f, 3800f) },
        ["Indianapolis"] = new[] { ("Mickey", 2300f, 2480f), ("Mouse", 2480f, 2620f), ("Snake Pit", 3200f, 3400f) },
        ["Interlagos"] = new[] { ("S do Senna Entry", 100f, 250f), ("S do Senna Exit", 250f, 400f), ("Curva do Sol", 450f, 620f), ("Descida do Lago Entry", 1100f, 1300f), ("Descida do Lago Exit", 1300f, 1480f), ("Ferradura Entry", 1600f, 1780f), ("Ferradura Exit", 1800f, 1980f), ("Laranjinha", 2000f, 2180f), ("Pinheirinho", 2250f, 2420f), ("Bico de Pato", 2450f, 2620f), ("Mergulho", 2700f, 2900f), ("Juncao", 3000f, 3200f), ("Subida dos Boxes", 3400f, 3580f), ("Arquibancadas", 3800f, 3980f) },
        ["Jerez"] = new[] { ("Expo 92", 150f, 300f), ("Michelin", 350f, 480f), ("Sito Pons", 1100f, 1350f), ("Pedrosa", 1600f, 1800f), ("Senna Chicane", 2000f, 2200f), ("Aspar", 2300f, 2480f), ("Alex Criville", 2700f, 2900f), ("Peluqui", 3000f, 3180f), ("Ferrari", 3300f, 3480f), ("Angel Nieto", 3600f, 3800f), ("Lorenzo", 4000f, 4200f) },
        // Kansai: measured on the AMS2 corner map from real laps (15 Oct 2026); the estimates were 200-400 m early and had 200R
        // before the Hairpin, so names fell on the wrong corners.
        ["Kansai"] = new[] { ("First Curve", 300f, 520f), ("Second Curve", 520f, 690f), ("S Curves Entry", 706f, 866f), ("S Curves Mid", 874f, 1010f), ("S Curves Late", 1018f, 1166f), ("S Curves Exit", 1176f, 1372f), ("Dunlop Curve", 1378f, 1874f), ("Degner 1", 1940f, 2056f), ("Degner 2", 2098f, 2238f), ("Hairpin", 2560f, 2698f), ("200R", 2752f, 3398f), ("Spoon Entry", 3430f, 3620f), ("Spoon Exit", 3620f, 3810f), ("130R", 4612f, 4876f), ("Casio Triangle Entry", 5032f, 5134f), ("Casio Triangle Exit", 5136f, 5194f), ("Final Corner", 5202f, 5452f) },
        ["Kyalami"] = new[] { ("The Kink", 150f, 300f), ("Crowthorne", 400f, 600f), ("Jukskei Sweep Entry", 700f, 900f), ("Jukskei Sweep Mid", 900f, 1080f), ("Jukskei Sweep Exit", 1100f, 1280f), ("Barbeque Bend", 1400f, 1580f), ("Sunset", 1800f, 2000f), ("Clubhouse", 2100f, 2300f), ("The Esses", 2400f, 2600f), ("Leeukop", 2700f, 2900f), ("Mineshaft", 3000f, 3180f), ("The Crocodiles", 3200f, 3400f), ("Cheetah", 3500f, 3680f), ("Ingwe", 3800f, 3980f) },
        ["Long Beach"] = new[] { ("Fountain Entry", 500f, 630f), ("Fountain Exit", 650f, 780f), ("The Hairpin", 2780f, 2960f) },
        ["Montreal"] = new[] { ("Virage Senna Entry", 150f, 280f), ("Virage Senna Exit", 300f, 420f), ("Chicane Entry", 1580f, 1720f), ("Chicane Exit", 1730f, 1860f), ("L'Epingle", 2000f, 2200f), ("Wall of Champions Entry", 3850f, 4020f), ("Wall of Champions Exit", 4050f, 4180f) },
        ["Mosport"] = new[] { ("Moss Corner", 600f, 800f), ("Quebec Corner", 1000f, 1200f), ("Moss Hairpin Entry", 1530f, 1680f), ("Moss Hairpin Exit", 1700f, 1830f), ("Esses Entry", 3000f, 3200f), ("Esses Exit", 3220f, 3400f), ("White Corner", 3600f, 3800f) },
        ["Nurburgring Nordschleife"] = new[] { ("Antoniusbuche", 250f, 450f), ("Hatzenbach", 1100f, 1400f), ("Flugplatz", 2100f, 2400f), ("Schwedenkreuz", 2700f, 2950f), ("Aremberg", 3400f, 3650f), ("Fuchsrohre", 4200f, 4500f), ("Adenauer Forst", 4900f, 5200f), ("Metzgesfeld", 5700f, 5950f), ("Kallenhard", 6200f, 6450f), ("Wehrseifen", 6900f, 7200f), ("Breidscheid", 7400f, 7650f), ("Ex-Muhle", 7900f, 8100f), ("Bergwerk", 8600f, 8900f), ("Kesselchen", 9400f, 9650f), ("Klostertal", 10100f, 10400f), ("Hohe Acht", 11300f, 11600f), ("Karussell", 12000f, 12400f), ("Pflanzgarten", 13800f, 14200f), ("Stefan Bellof S", 14600f, 14950f), ("Schwalbenschwanz", 15300f, 15650f), ("Brunnchen", 16000f, 16350f), ("Eiskurve", 16700f, 16950f), ("Kleines Karussell", 17300f, 17600f), ("Galgenkopf", 18000f, 18300f), ("Dottinger Hohe", 18600f, 18900f) },
        ["Road Atlanta"] = new[] { ("Esses Entry", 620f, 780f), ("Esses Mid", 800f, 960f), ("Esses Exit", 1000f, 1180f), ("Turn 10a", 2700f, 2880f), ("Turn 10b", 2900f, 3050f) },
        ["Sebring"] = new[] { ("Kristensen Corner", 600f, 800f), ("Big Bend", 1500f, 1750f), ("The Hairpin", 2100f, 2350f), ("Bishop Bend", 4000f, 4200f), ("Gendebien Entry", 4600f, 4800f), ("Gendebien Exit", 4800f, 4980f), ("Sunset Bend", 5400f, 5650f) },
        ["Virginia"] = new[] { ("Snake Entry", 850f, 1020f), ("Snake Mid", 1100f, 1300f), ("Snake Late", 1350f, 1550f), ("Snake Exit", 1600f, 1800f), ("Climbing Esses Entry", 1900f, 2100f), ("Climbing Esses Mid", 2150f, 2350f), ("Climbing Esses Exit", 2400f, 2580f), ("South Bend", 2600f, 2800f), ("Oak Tree", 2900f, 3100f), ("NASCAR Bend", 3400f, 3600f), ("Hog Pen", 3800f, 4000f), ("Roller Coaster", 4200f, 4500f), ("Final Turn", 4900f, 5100f) },
        ["Watkins Glen"] = new[] { ("The 90", 250f, 430f), ("Esses Entry", 550f, 720f), ("Esses Mid", 750f, 900f), ("Esses Exit", 950f, 1120f), ("Inner Loop Entry", 1700f, 1850f), ("Inner Loop Mid", 1860f, 1980f), ("Inner Loop Late", 1980f, 2080f), ("Inner Loop Exit", 2080f, 2200f), ("Carousel", 2700f, 2950f), ("Toe of the Boot", 3500f, 3720f) },
        ["Ascurra"] = new[] { ("Curva do Morro", 80f, 180f), ("Curva da Descida", 520f, 620f), ("Esse", 830f, 960f) },
        ["Brasilia"] = new[] { ("Curva do Lago", 200f, 400f), ("Esse do Senna", 1500f, 1750f), ("Pinheirinho", 3000f, 3250f), ("Curva do Sol", 4200f, 4450f) },
        ["Campo Grande"] = new[] { ("Curva da Prefeitura", 120f, 280f), ("Retao", 1050f, 1220f), ("Curva do Parque", 2100f, 2280f), ("Horquilla", 2880f, 3080f) },
        ["Cascais"] = new[] { ("Curva do Mar", 120f, 260f), ("Cascais Centro", 750f, 920f), ("Praia Chicane", 1450f, 1620f), ("Baluarte", 2200f, 2380f) },
        ["Cascavel"] = new[] { ("Curva 1", 180f, 350f), ("Esse do Lago", 780f, 980f), ("Curva da Barragem", 1450f, 1650f), ("Curvao", 2150f, 2400f) },
        ["Cordoba"] = new[] { ("Horquilla Central", 900f, 1100f), ("Curva del Parque", 2650f, 2850f) },
        ["Curitiba"] = new[] { ("Curva do Sol", 150f, 320f), ("Esse Senna", 700f, 920f), ("Pinheirinho", 1500f, 1700f), ("Baciao", 2050f, 2250f), ("Curva da Lagoa", 2650f, 2850f), ("Retao dos Boxes", 3300f, 3520f) },
        ["Curvelo"] = new[] { ("Curva 1", 120f, 260f), ("Curva do Morro", 820f, 1000f), ("Esse", 1320f, 1520f), ("Curvao Final", 2150f, 2380f) },
        ["Foz"] = new[] { ("Curva das Cataratas", 120f, 280f), ("Retao Principal", 820f, 1000f), ("Curva da Ponte", 1620f, 1800f), ("Chicane", 2420f, 2600f) },
        ["Goiania"] = new[] { ("Curva do Sol", 170f, 350f), ("Curva da Sombra", 1400f, 1620f), ("Esse do Cafe", 2100f, 2350f) },
        ["Granja Viana"] = new[] { ("Esse", 310f, 380f), ("Hairpin", 680f, 750f), ("Curva do Lago", 960f, 1020f) },
        ["Guapore"] = new[] { ("Curva 1", 150f, 310f), ("Curva do Morro", 980f, 1170f), ("Esse", 1850f, 2080f) },
        ["Ibarra"] = new[] { ("Horquilla", 1350f, 1530f), ("Curva del Lago", 2370f, 2550f) },
        ["Jacarepagua"] = new[] { ("Curva do Sol", 220f, 440f), ("Esse do Cafe", 1000f, 1280f), ("Curva Norte", 2500f, 2750f), ("Molykote", 3350f, 3600f), ("Vitoria", 4300f, 4550f) },
        ["Londrina"] = new[] { ("Curva 1", 170f, 330f), ("Esse", 1050f, 1270f), ("Curva do Cafe", 2000f, 2220f), ("Ultima Curva", 2750f, 2980f) },
        ["Ortona"] = new[] { ("Castello", 100f, 250f), ("Porto", 780f, 950f), ("Lungomare", 1520f, 1700f), ("Municipio", 2200f, 2380f) },
        ["Salvador"] = new[] { ("Curva do Farol", 100f, 240f), ("Curva da Praia", 920f, 1080f), ("Chicane", 1570f, 1740f), ("Curva do Porto", 2250f, 2430f), ("Horquilla", 2700f, 2880f) },
        ["Santa Cruz do Sul"] = new[] { ("Curva do Centro", 770f, 940f), ("Chicane", 1460f, 1630f), ("Curva da Prefeitura", 2150f, 2340f), ("Horquilla Final", 2850f, 3050f) },
        ["Taruma"] = new[] { ("Largada", 150f, 310f), ("Curva do S", 700f, 900f), ("Curva da Bacalhoada", 1300f, 1520f), ("Morro", 1920f, 2120f), ("Curva do Lago", 2250f, 2450f), ("Curva Final", 2850f, 3020f) },
        ["Velo Citta"] = new[] { ("S do Lago", 660f, 870f), ("Curva do Cafe", 1250f, 1450f), ("Pinheirinho", 2360f, 2570f), ("Curva Final", 3230f, 3420f) },
        ["Velopark"] = new[] { ("S de Senna", 630f, 850f), ("Curva do Lago", 1200f, 1400f), ("Horquilla", 2300f, 2500f), ("Curva Final", 2850f, 3000f) },
        ["Buskerud"] = new[] { ("Hairpin", 60f, 150f), ("Gravel Entry", 360f, 460f), ("Joker Split", 760f, 850f), ("Final Hairpin", 1120f, 1210f) },
        ["Speedland"] = new[] { ("Joker Split", 290f, 380f), ("Gravel Section", 540f, 630f), ("Hairpin", 780f, 870f), ("Final Turn", 1120f, 1190f) },
        ["Tykki"] = new[] { ("Start Turn", 50f, 120f), ("Gravel Entry", 300f, 400f), ("Joker Split", 430f, 520f), ("Hairpin", 680f, 770f), ("Final Corner", 960f, 1060f) },
    };

    /// <summary>
    /// The names for a track as the game calls it ("SpaFrancorchamps", "ImolaAMS2", "Nurburgring_2025"): the catalogue entry
    /// whose letters are in the game's name (the longest one: "Nurburgring Nordschleife" is not in "Nurburgring_2025"), or
    /// else one that contains the game's name. Empty when the track is not in the catalogue.
    /// </summary>
    public static IReadOnlyList<(string Name, float StartM, float EndM)> Generic(string track)
    {
        string key = Key(track);
        if (key.Length < 4) return Array.Empty<(string, float, float)>();
        var inName = Tracks.Where(t => key.Contains(Key(t.Key))).OrderByDescending(t => Key(t.Key).Length).FirstOrDefault();
        if (inName.Value != null) return inName.Value;
        var around = Tracks.Where(t => Key(t.Key).Contains(key)).OrderBy(t => Key(t.Key).Length).FirstOrDefault();
        return around.Value ?? Array.Empty<(string, float, float)>();
    }

    private static string Key(string s) =>
        new string(s.Normalize(System.Text.NormalizationForm.FormD).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
}
