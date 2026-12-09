using System.IO;
using System.Text.Json;
using PitCrewSharp.Core.Strategy;
using static PitCrewSharp.Core.Setup.SetupParam;

namespace PitCrewSharp.Core.Setup;

/// <summary>
/// Welke instellingen een auto heeft, per spel en per klasse.
///
/// Volgorde van zekerheid:
///  1. Het setupbestand van het spel zelf (LMU .svm, AC .ini): daar staat per
///     instelling of hij verstelbaar is. Zie <see cref="SetupFileReader"/>.
///  2. Een eigen aanvulling van de speler: <c>carlo_setup_overrides.json</c>
///     in de PitCrew-map, per auto of klasse ("add"/"remove").
///  3. De klassentabel hieronder. Voor AMS2 is dat de enige bron, want AMS2
///     schrijft zijn setups binair weg. De tabel is per klassefamilie: welke
///     knoppen die soort auto in AMS2 heeft (een Formula Vee heeft geen
///     vleugels, een GT3 wel TC en ABS, de meeste historische auto's geen van
///     beide). Wat de telemetrie laat zien vult het aan: geeft het spel een
///     ABS- of TC-stand door, dan heeft de auto het.
/// </summary>
public static class SetupCatalog
{
    private static readonly SetupParam[] Mechanical =
        { TyrePressure, Camber, Toe, Springs, AntiRollBar, SlowBump, SlowRebound, RideHeight, BrakeBias, BrakePressure };

    private static readonly SetupParam[] Dampers4 = { FastBump, FastRebound };

    /// <summary>Klassefamilies: wat die soort auto (in AMS2) kan verstellen.</summary>
    private static readonly Dictionary<string, SetupParam[]> Families = new()
    {
        ["formula_modern"] = Combine(Mechanical, Dampers4, new[] { Caster, Packers, FrontWing, RearWing, BrakeDucts, Radiator, DiffPower, DiffCoast, DiffPreload, FinalDrive, GearRatios, EngineBraking }),
        ["formula_winged"] = Combine(Mechanical, new[] { FrontWing, RearWing, BrakeDucts, Radiator, DiffPower, DiffCoast, GearRatios }),
        ["formula_vintage"] = new[] { TyrePressure, Camber, Toe, Springs, AntiRollBar, SlowBump, SlowRebound, RideHeight, BrakeBias, GearRatios },
        ["formula_vee"] = new[] { TyrePressure, Camber, Toe, RideHeight, BrakeBias },
        ["gt_modern"] = Combine(Mechanical, Dampers4, new[] { RearWing, BrakeDucts, Radiator, DiffPreload, TractionControl, Abs }),
        ["gt_classic"] = Combine(Mechanical, Dampers4, new[] { FrontWing, RearWing, BrakeDucts, Radiator, DiffPower, DiffCoast, DiffPreload, FinalDrive, GearRatios }),
        ["proto_modern"] = Combine(Mechanical, Dampers4, new[] { Packers, RearWing, BrakeDucts, Radiator, DiffPreload, TractionControl, EngineMap }),
        ["proto_classic"] = Combine(Mechanical, Dampers4, new[] { FrontWing, RearWing, BrakeDucts, Radiator, DiffPower, DiffCoast, FinalDrive, GearRatios }),
        ["touring"] = Combine(Mechanical, new[] { BrakeDucts, Radiator, DiffPreload, GearRatios, FinalDrive }),
        ["stock"] = Combine(Mechanical, new[] { RearWing, BrakeDucts, Radiator, GearRatios, FinalDrive }),
        ["cup"] = new[] { TyrePressure, Camber, Toe, Springs, AntiRollBar, RideHeight, BrakeBias, BrakePressure },
        ["road"] = Combine(Mechanical, new[] { TractionControl, Abs, FinalDrive }),
        ["kart"] = new[] { TyrePressure, Camber, Toe, FinalDrive },
        ["offroad"] = new[] { TyrePressure, Springs, AntiRollBar, SlowBump, SlowRebound, RideHeight, BrakeBias, DiffPower, DiffCoast, GearRatios },
        ["generic"] = new[] { TyrePressure, Camber, Toe, Springs, AntiRollBar, RideHeight, BrakeBias },

        // LMU: dit is de terugval. Het setupbestand is leidend.
        ["lmu_hypercar"] = Combine(Mechanical, Dampers4, new[] { Packers, RearWing, BrakeDucts, Radiator, DiffPreload, TractionControl, EngineMap }),
        ["lmu_lmp2"] = Combine(Mechanical, Dampers4, new[] { Packers, RearWing, BrakeDucts, Radiator, DiffPreload, TractionControl }),
        ["lmu_lmp3"] = Combine(Mechanical, Dampers4, new[] { Packers, RearWing, BrakeDucts, Radiator, DiffPower, TractionControl }),
        ["lmu_gt"] = Combine(Mechanical, Dampers4, new[] { Packers, RearWing, BrakeDucts, Radiator, DiffPreload, TractionControl, Abs }),

        // AC: terugval als er (nog) geen setup van de auto is opgeslagen.
        ["ac_generic"] = Combine(Mechanical, new[] { FrontWing, RearWing, DiffPower, DiffCoast, FinalDrive, TractionControl, Abs }),
    };

    /// <summary>AMS2-klasse (zoals het spel hem meldt, zie VehicleClasses) naar familie.</summary>
    private static readonly Dictionary<string, string> Ams2Classes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["F-Ultimate"] = "formula_modern", ["F-Ultimate_Gen1"] = "formula_modern", ["F-Ultimate_Gen2"] = "formula_modern",
        ["F-Reiza"] = "formula_modern", ["F-V10_Gen1"] = "formula_modern", ["F-V10_Gen2"] = "formula_modern",
        ["F-V10_Gen3"] = "formula_modern", ["F-V8_Gen1"] = "formula_modern", ["F-V8_Gen2"] = "formula_modern",
        ["F-Hitech_Gen1"] = "formula_modern", ["F-Hitech_Gen2"] = "formula_modern",
        ["F-USA_Gen1"] = "formula_modern", ["F-USA_Gen2"] = "formula_modern", ["F-USA_Gen3"] = "formula_modern",
        ["F-USA_2023"] = "formula_modern", ["FE-G1"] = "formula_modern",
        ["F-3"] = "formula_winged", ["F-Inter"] = "formula_winged", ["F-Trainer"] = "formula_winged",
        ["F-Trainer_A"] = "formula_winged", ["F-Classic_Gen2"] = "formula_winged", ["F-Classic_Gen3"] = "formula_winged",
        ["F-Classic_Gen4"] = "formula_winged", ["F-Retro_Gen1"] = "formula_winged", ["F-Retro_Gen2"] = "formula_winged",
        ["F-Retro_Gen3"] = "formula_winged",
        ["F-Vintage_Gen1"] = "formula_vintage", ["F-Vintage_Gen2"] = "formula_vintage",
        ["F-Classic_Gen1"] = "formula_vintage", ["F-Junior"] = "formula_vintage",
        ["F-Vee"] = "formula_vee", ["F-Vee_Gen2"] = "formula_vee",
        ["F-Dirt"] = "offroad",

        ["GT3"] = "gt_modern", ["GT3_Gen2"] = "gt_modern", ["GT4"] = "gt_modern", ["GT5"] = "gt_modern",
        ["GTE"] = "gt_modern", ["GTOpen"] = "gt_modern",
        ["GT1"] = "gt_classic", ["GT1_LD"] = "gt_classic", ["GT1_05"] = "gt_classic", ["GT2_05"] = "gt_classic",
        ["GTR_04"] = "gt_classic", ["Procar"] = "gt_classic", ["Group A"] = "touring",

        ["LMDh"] = "proto_modern", ["DPI"] = "proto_modern", ["LMP2"] = "proto_modern", ["LES_2025"] = "proto_modern",
        ["P1Gen2"] = "proto_modern",
        ["LMP1_05"] = "proto_classic", ["LMP2_05"] = "proto_classic", ["LMP2_Gen1"] = "proto_classic",
        ["Group C"] = "proto_classic", ["P1"] = "proto_classic", ["P2"] = "proto_classic",
        ["P3"] = "proto_classic", ["P4"] = "proto_classic",

        ["StockCar99"] = "stock", ["StockCarV8"] = "stock", ["StockCarV8_2020"] = "stock",
        ["StockCarV8_2021"] = "stock", ["StockCarV8_2022"] = "stock", ["StockCarV8_2023"] = "stock",
        ["StockCarV8_2024"] = "stock", ["Stock_USA_Gen1"] = "stock", ["Stock_USA_Gen2"] = "stock",
        ["Stock_USA_Gen3"] = "stock", ["Stock_USA_Gen3_LM"] = "stock", ["Opala79"] = "touring",
        ["Opala86"] = "touring", ["OldStock"] = "touring", ["SuperV8"] = "touring", ["Montana"] = "touring",
        ["ST96"] = "touring", ["STT"] = "touring", ["TC60S"] = "touring", ["TC60S2"] = "touring", ["TC70S"] = "touring",

        ["Carrera Cup"] = "cup", ["SprintRace"] = "cup", ["Super Trofeo"] = "cup", ["Trofeo_2005"] = "cup",
        ["CopaUno"] = "cup", ["CopaClassicB"] = "cup", ["CopaClassicFL"] = "cup", ["CopaFusca"] = "cup",
        ["Cat620R"] = "cup", ["Cat_Academy"] = "cup", ["Cat_Superlight"] = "cup", ["Cat_Supersport"] = "cup",
        ["ARC_Cam"] = "cup", ["MiniChallenge"] = "cup", ["G40Cup"] = "cup", ["G55Supercup"] = "cup",
        ["LancerCup"] = "cup", ["TSICup"] = "cup",

        ["Hypercars"] = "road", ["Supercars"] = "road", ["Street"] = "road", ["Hot Cars"] = "road",
        ["Kart125cc"] = "kart", ["KartGX390"] = "kart", ["KartRental"] = "kart", ["KartShifter"] = "kart",
        ["SuperKart"] = "kart", ["Kartcross"] = "offroad", ["CopaTruck"] = "touring", ["RX"] = "offroad",
    };

    /// <summary>
    /// RaceRoom's class (the name in r3e-data.json, 104 classes on 22 November 2026) to a family, by its name. Until 22 November
    /// RaceRoom had no table and every car got the general list; the setup screen (SetupScreenMemory) now says per car what is
    /// there, this is what is assumed for the tabs not opened yet. Order matters: "FR X-22 Cup" is a formula car before it is
    /// a cup car, "Touring Cars Cup" touring.
    /// </summary>
    internal static string? RaceRoomFamily(string carClass)
    {
        var c = (carClass ?? "").Trim();
        if (c.Length == 0) return null;
        bool Has(string s) => c.Contains(s, StringComparison.OrdinalIgnoreCase);
        int year = System.Text.RegularExpressions.Regex.Match(c, @"\b(19|20)\d\d\b") is { Success: true } m ? int.Parse(m.Value) : 0;

        if (Has("Safety Car") || Has("Shopping Cart") || Has("Hypercars") || Has("Drift") || Has("Mach E") || Has("Super Racer")) return "road";
        if (Has("ID. R") || Has("e-Racer")) return "generic";
        if (Has("Crossl")) return "formula_vintage";
        if (Has("FR X-90") || Has("FR US") || Has("FR X-17") || Has("FR X-22") || Has("FRX-22")) return "formula_modern";
        if (Has("FR2") || Has("FR3") || Has("FRJ") || Has("Tatuus") || Has("F4")) return "formula_winged";
        if (Has("DTM")) return year >= 2021 || Has("Esports 2022") ? "gt_modern" : year >= 2013 ? "gt_classic" : "touring";
        if (Has("Mercedes-AMG Motorsport")) return "touring";
        if (Has("WTCC") || Has("WTCR") || Has("Touring") || Has("Truck") || Has("German Nationals")) return "touring";
        if (Has("Group C")) return "proto_classic";
        if (c is "P1" or "P2" || Has("Dpi")) return "proto_modern";
        if (Has("GTR 1") || Has("GTO Classics") || Has("Group 2") || Has("Group 4") || Has("Group 5") || Has("Silhouette")
            || Has("Procar") || Has("Hillclimb")) return "gt_classic";
        if (Has("Cup") || Has("Trophy") || Has("Praga") || Has("Porsche Esports")) return "cup";
        if (Has("GT Masters") || Has("GTR 2") || Has("GTR 3") || Has("GTR 4") || c is "GT2" or "GTE" || Has("KTM GTX")) return "gt_modern";
        if (Has("RaceRoom Esports")) return "gt_modern";
        return null;
    }

    /// <summary>Klassen met een verstelbare achtervleugel binnen een familie die er meestal geen heeft.</summary>
    private static readonly Dictionary<string, SetupParam[]> Ams2Extras = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Carrera Cup"] = new[] { RearWing, Abs },
        ["Super Trofeo"] = new[] { RearWing, Abs, TractionControl },
        ["G55Supercup"] = new[] { RearWing },
        ["SuperKart"] = new[] { FrontWing, RearWing },
    };

    /// <summary>
    /// Het profiel voor deze auto. Het setupbestand (als dat er is) gaat voor;
    /// anders de klassentabel, aangevuld met wat de telemetrie laat zien en
    /// met de eigen aanvullingen van de speler.
    /// </summary>
    public static CarSetupProfile For(string game, string car, string carClass,
                                      CarSetupProfile? fromFile = null,
                                      bool telemetryHasAbs = false, bool telemetryHasTc = false,
                                      string? overridesPath = null)
    {
        CarSetupProfile profile;
        if (fromFile != null)
        {
            profile = new CarSetupProfile
            {
                Game = game, Car = car, CarClass = carClass,
                Adjustable = new(fromFile.Adjustable), Verified = fromFile.Verified,
                Source = fromFile.Source, SourceKey = fromFile.SourceKey, SourceArgs = fromFile.SourceArgs,
                Current = fromFile.Current, Steps = fromFile.Steps, Compounds = new(fromFile.Compounds),
                Limits = new(fromFile.Limits), GameBrakes = fromFile.GameBrakes,
            };
            foreach (var (slot, evidence) in fromFile.Capabilities) profile.Capabilities[slot] = evidence;
        }
        else
        {
            var (family, source) = FamilyFor(game, carClass);
            var set = new HashSet<SetupParam>(Families[family]);
            if (IsAms2(game) && Ams2Extras.TryGetValue(carClass, out var extra)) set.UnionWith(extra);
            var (key, args) = SourceKeyFor(source);
            profile = new CarSetupProfile
            {
                Game = game, Car = car, CarClass = carClass,
                Adjustable = set, Verified = false, Source = source, SourceKey = key, SourceArgs = args,
            };
        }

        // De telemetrie weet het zeker: een stand doorgeven betekent dat hij er is.
        if (telemetryHasAbs) profile.Adjustable.Add(Abs);
        if (telemetryHasTc) profile.Adjustable.Add(TractionControl);

        if (overridesPath != null) SetupOverrides.Apply(profile, overridesPath);
        return profile;
    }

    private static (string Family, string Source) FamilyFor(string game, string carClass)
    {
        if (IsAms2(game))
        {
            if (Ams2Classes.TryGetValue(carClass, out var fam)) return (fam, $"AMS2-klasse {carClass}");
            // Varianten als "F-Hitech_Gen2_HD": het begin herkennen.
            var hit = Ams2Classes.Keys.Where(k => carClass.StartsWith(k, StringComparison.OrdinalIgnoreCase))
                                      .OrderByDescending(k => k.Length).FirstOrDefault();
            if (hit != null) return (Ams2Classes[hit], $"AMS2-klasse {hit}");
            return ("generic", "algemeen (klasse onbekend)");
        }
        if (IsLmu(game))
        {
            var c = carClass.ToUpperInvariant();
            if (c.Contains("HYPER") || c.Contains("LMH") || c.Contains("LMDH")) return ("lmu_hypercar", "LMU-klasse Hypercar");
            if (c.Contains("LMP2")) return ("lmu_lmp2", "LMU-klasse LMP2");
            if (c.Contains("LMP3")) return ("lmu_lmp3", "LMU-klasse LMP3");
            if (c.Contains("GT")) return ("lmu_gt", "LMU-klasse GT");
            return ("generic", "algemeen (LMU-klasse onbekend)");
        }
        if (IsAc(game)) return ("ac_generic", "AC algemeen (geen opgeslagen setup)");
        if (IsRaceRoom(game))
        {
            var fam = RaceRoomFamily(carClass);
            return fam == null ? ("generic", "algemeen (klasse onbekend)") : (fam, $"RaceRoom-klasse {carClass}");
        }
        return ("generic", "algemeen");
    }

    /// <summary>Families whose cars brake on carbon discs: modern formula cars, prototypes, hypercars, LMP2.</summary>
    private static readonly HashSet<string> CarbonFamilies = new() { "formula_modern", "proto_modern", "lmu_hypercar", "lmu_lmp2" };

    /// <summary>Carbon brakes (see <see cref="BrakeWindow"/>): by the class family, so the same for every source of the profile.</summary>
    public static bool HasCarbonBrakes(string game, string carClass) => CarbonFamilies.Contains(FamilyFor(game, carClass ?? "").Family);

    /// <summary>The text key for the screen that goes with a source of <see cref="FamilyFor"/>.</summary>
    private static (string Key, string[] Args) SourceKeyFor(string source)
    {
        foreach (var prefix in new[] { "AMS2", "LMU", "RaceRoom" })
            if (source.StartsWith(prefix + "-klasse ", StringComparison.Ordinal))
                return ("ui.carlo.src.game_class", new[] { prefix, source[(prefix.Length + 8)..] });
        return source switch
        {
            "algemeen (klasse onbekend)" or "algemeen (LMU-klasse onbekend)" => ("ui.carlo.src.generic_unknown_class", Array.Empty<string>()),
            "AC algemeen (geen opgeslagen setup)" => ("ui.carlo.src.ac_generic", Array.Empty<string>()),
            _ => ("ui.carlo.src.generic", Array.Empty<string>()),
        };
    }

    public static bool IsAms2(string game) => game.Contains("Automobilista", StringComparison.OrdinalIgnoreCase) || game.Equals("AMS2", StringComparison.OrdinalIgnoreCase);
    public static bool IsRaceRoom(string game) => game.Contains("RaceRoom", StringComparison.OrdinalIgnoreCase)
        || game.Equals("R3E", StringComparison.OrdinalIgnoreCase) || game.Equals("RR", StringComparison.OrdinalIgnoreCase);
    public static bool IsLmu(string game) => game.Contains("Le Mans", StringComparison.OrdinalIgnoreCase) || game.Equals("LMU", StringComparison.OrdinalIgnoreCase);
    /// <summary>The original Assetto Corsa, whose setup files and classes this catalog reads.</summary>
    public static bool IsAc(string game) => game.Equals("Assetto Corsa", StringComparison.OrdinalIgnoreCase)
        || game.Equals("AC", StringComparison.OrdinalIgnoreCase);

    private static SetupParam[] Combine(params SetupParam[][] parts) => parts.SelectMany(p => p).Distinct().ToArray();
}
