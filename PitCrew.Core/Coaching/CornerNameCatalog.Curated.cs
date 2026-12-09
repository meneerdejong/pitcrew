namespace PitCrewSharp.Core.Coaching;

public static partial class CornerNameCatalog
{
    /// <summary>
    /// Corner names placed by hand on the game's own lap distance (metres from its start line), checked against the corner
    /// maps built from real laps (1 October 2026). For these layouts the generic list fitted badly: at Brands Hatch it put
    /// Paddock Hill Bend on the GP loop, at Laguna Seca the Andretti Hairpin one corner late, at the Nürburgring the
    /// Mercedes-Arena on the Dunlop-Kehre. Corners without a commonly used name stay "turn n".
    /// No articles in the names ("Bus Stop", not "the Bus Stop"): they are spoken in every language.
    /// </summary>
    private static readonly Dictionary<string, (string Name, float AtM)[]> Placed = new()
    {
        [Key("Automobilista 2", "SpaFrancorchamps", "Spa_Francorchamps_2022")] = new[]
        {
            ("La Source", 266f), ("Eau Rouge", 882f), ("Raidillon", 1034f), ("Les Combes", 2290f), ("Les Combes", 2408f),
            ("Malmedy", 2558f), ("Rivage", 2948f), ("Pouhon", 3670f), ("Fagnes", 4412f), ("Fagnes", 4530f), ("Campus", 4830f),
            ("Stavelot", 5022f), ("Blanchimont", 5832f), ("Blanchimont", 6064f), ("Bus Stop", 6634f), ("Bus Stop", 6684f),
        },
        [Key("Automobilista 2", "BrandsHatch", "BrandsHatch_GP")] = new[]
        {
            ("Paddock Hill Bend", 254f), ("Druids", 614f), ("Graham Hill Bend", 830f), ("Surtees", 1244f), ("Hawthorn Bend", 2039f),
            ("Westfield Bend", 2359f), ("Sheene Curve", 2718f), ("Stirlings", 2984f), ("Clearways", 3537f),
        },
        [Key("Automobilista 2", "ImolaAMS2", "Imola_GP_2018")] = new[]
        {
            ("Tamburello", 453f), ("Tamburello", 552f), ("Tamburello", 676f), ("Villeneuve", 1086f), ("Villeneuve", 1202f),
            ("Tosa", 1490f), ("Piratella", 2190f), ("Acque Minerali", 2553f), ("Acque Minerali", 2721f),
            ("Variante Alta", 3113f), ("Variante Alta", 3184f), ("Rivazza", 3986f),
        },
        [Key("Automobilista 2", "Laguna_Seca", "Laguna_Seca_2020")] = new[]
        {
            ("Andretti Hairpin", 556f), ("Corkscrew", 2531f), ("Corkscrew", 2624f), ("Rainey Curve", 2808f),
        },
        [Key("Automobilista 2", "Daytona", "Daytona_Road_Course")] = new[]
        {
            ("International Horseshoe", 417f), ("West Horseshoe", 1765f), ("NASCAR 1", 2614f), ("Bus Stop", 3818f),
            ("Bus Stop", 3939f), ("Bus Stop", 4086f), ("NASCAR 3", 4659f),
        },
        [Key("Automobilista 2", "Nurburgring_2025", "Nurb_GP_2025")] = new[]
        {
            ("Haug-Haken", 643f), ("Mercedes-Arena", 936f), ("Dunlop-Kehre", 2467f), ("Schumacher-S", 2850f),
            ("Schumacher-S", 3019f), ("NGK-Schikane", 4499f), ("NGK-Schikane", 4575f), ("Coca-Cola-Kurve", 4858f),
        },
        // Placed on the corner maps of the owner's laps (17 Oct 2026). The generic lists had been fitted at a wrong offset:
        // LMU Spa had Pouhon on La Source and Eau Rouge on Fagnes; AMS2 Monza had Curva Biassono on the first chicane and
        // Seconda Variante on Curva Grande (the generic Monza list has them out of order and no Parabolica).
        [Key("Le Mans Ultimate", "Circuit de Spa-Francorchamps", "")] = new[]
        {
            ("La Source", 276f), ("Eau Rouge", 1041f), ("Raidillon", 1187f), ("Les Combes", 2284f), ("Les Combes", 2395f),
            ("Malmedy", 2529f), ("Rivage", 2943f), ("Pouhon", 3837f), ("Fagnes", 4375f), ("Fagnes", 4555f), ("Campus", 4827f),
            ("Stavelot", 5095f), ("Blanchimont", 5781f), ("Blanchimont", 6069f), ("Bus Stop", 6601f), ("Bus Stop", 6691f),
        },
        [Key("Automobilista 2", "Monza", "Monza_2005")] = new[]
        {
            ("Prima Variante", 918f), ("Prima Variante", 986f), ("Curva Grande", 1425f), ("Seconda Variante", 2137f),
            ("Seconda Variante", 2206f), ("Lesmo 1", 2562f), ("Lesmo 2", 2882f), ("Ascari", 3946f), ("Ascari", 4054f),
            ("Ascari", 4164f), ("Parabolica", 5292f),
        },
        // Only the corners the map shows beyond doubt: the long right after the start, the hairpin, the Motodrom's left
        // and the long right onto the straight.
        [Key("Automobilista 2", "Hockenheim", "GP")] = new[]
        {
            ("Nordkurve", 269f), ("Spitzkehre", 2089f), ("Sachskurve", 3832f), ("Südkurve", 4182f),
        },
        // AMS2's 24h layout, 25.4 km and 76 corners on the map: only the ones its shape leaves no doubt about. Galgenkopf is
        // the last corner before the 2.8 km straight, the Karussell the one slow 205° left, Klostertal the slow right just
        // before it, Bergwerk the slow right after Lauda-Links, Adenauer Forst the slow left-right, Aremberg the slow right
        // after the 248 km/h left of Schwedenkreuz, Flugplatz the fast right before it. The rest stays "turn n".
        [Key("Automobilista 2", "Nurburgring_2020", "Nordschleife_2025_24hr")] = new[]
        {
            ("Flugplatz", 6666f), ("Schwedenkreuz", 7918f), ("Aremberg", 8195f), ("Adenauer Forst", 9501f),
            ("Adenauer Forst", 9615f), ("Bergwerk", 13259f), ("Klostertal", 15953f), ("Karussell", 16362f), ("Galgenkopf", 21798f),
        },
    };

    /// <summary>
    /// The names for a track, and whether they are placed on this game's own distances (then they are applied as they are,
    /// without looking for an offset, and they are final: no other list is fitted on the corners left without a name).
    /// Hand-placed names for the layout when there are any, otherwise the generic list for the circuit.
    /// </summary>
    public static (IReadOnlyList<(string Name, float StartM, float EndM)> Names, bool Exact) For(string game, string track, string variation)
    {
        if (Placed.TryGetValue(Key(game, track, variation), out var placed))
            return (placed.Select(p => (p.Name, p.AtM, p.AtM)).ToList(), true);
        // A Nordschleife layout is not the GP circuit of the same name: AMS2's 24h layout ("Nurburgring_2020",
        // "Nordschleife_2025_24hr") got the GP list, Mercedes Arena and Veedol Chicane on two corners of the Nordschleife.
        // The generic Nordschleife list is no better: with 60+ corners in 25 km any list "fits" somewhere (at offset 0 it put
        // Hatzenbach on the GP part and Döttinger Höhe, a straight, on a right-hander). No names until they are placed by hand.
        // Exact (final) as well, so the app does not fit the server's list on it either.
        if (Key(variation).Contains("nordschleife") || Key(track).Contains("nordschleife"))
            return (Array.Empty<(string, float, float)>(), true);
        return (Generic(track), false);
    }

    private static string Key(string game, string track, string variation) => $"{Key(game)}|{Key(track)}|{Key(variation)}";
}
