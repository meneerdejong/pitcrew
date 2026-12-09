using System.IO;
using System.Text;
using PitCrewSharp.Core.Install;
using PitCrewSharp.Core.Setup.Files;
using PitCrewSharp.Core.Strategy;
using static PitCrewSharp.Core.Setup.SetupParam;

namespace PitCrewSharp.Core.Setup;

/// <summary>
/// Leest de setupbestanden die LMU en AC zelf schrijven, om te weten welke
/// knoppen deze auto echt heeft. Het lezen zelf doet <see cref="SetupFiles"/>
/// (dezelfde lezer die setups ook kan schrijven); hier wordt er een
/// <see cref="CarSetupProfile"/> voor Carlo van gemaakt.
///
/// LMU schrijft de setup van de auto waarin je zit naar
/// <c>UserData\player\TempModFile.svm</c>. Elke regel is
/// <c>NaamSetting=stand//wat het spel toont</c>, en wat niet verstelbaar is
/// heet daar "N/A", "Non-adjustable" of "Fixed". Het getoonde deel ("P2",
/// "46.0:54.0", "6.5 deg") is meteen de huidige stand. Een instelling op zijn
/// standaardstand staat er uitgecommentarieerd ("//FrontAntiSwaySetting=6//60 N/mm"):
/// die is net zo goed verstelbaar. Tot 22 november 2026 sloeg Carlo die regels
/// over, zodat een verse setup bijna niets verstelbaars leek te hebben.
///
/// AC schrijft per auto <c>Documents\Assetto Corsa\setups\&lt;auto&gt;\...\*.ini</c>
/// met een blok per instelling die de auto heeft. Wat er staat is verstelbaar.
/// </summary>
public static class SetupFileReader
{
    /// <summary>De setup van de LMU-auto waar je nu in zit, of null.</summary>
    public static CarSetupProfile? ReadLmuCurrent(string car, string carClass)
    {
        foreach (var dir in SteamLibrary.GameFolders(@"steamapps\common\Le Mans Ultimate"))
        {
            var path = Path.Combine(dir, "UserData", "player", "TempModFile.svm");
            if (!File.Exists(path)) continue;
            try
            {
                // Een oud bestand hoort bij een eerdere sessie; dan niet gebruiken.
                if (DateTime.Now - File.GetLastWriteTime(path) > TimeSpan.FromHours(12)) return null;
                return FromSvm(SetupFiles.Load(path), car, carClass);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (SetupFormatException) { return null; }
        }
        return null;
    }

    /// <summary>De opgeslagen setup van een AC-auto (de laatst gebruikte), of null.</summary>
    public static CarSetupProfile? ReadAc(string carModel)
    {
        if (string.IsNullOrWhiteSpace(carModel)) return null;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                                "Assetto Corsa", "setups", carModel);
        if (!Directory.Exists(root)) return null;
        try
        {
            var newest = Directory.EnumerateFiles(root, "*.ini", SearchOption.AllDirectories)
                                  .OrderByDescending(File.GetLastWriteTime).FirstOrDefault();
            return newest == null ? null : FromAcIni(SetupFiles.Load(newest), carModel);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (SetupFormatException) { return null; }
    }

    public static CarSetupProfile ParseSvm(IEnumerable<string> lines, string car, string carClass) =>
        FromSvm(SetupFiles.Parse(Encoding.Latin1.GetBytes(string.Join("\n", lines)), SetupFormat.LmuSvm), car, carClass);

    public static CarSetupProfile FromSvm(SetupFile file, string car, string carClass)
    {
        var adjustable = new HashSet<SetupParam>();
        var current = new Dictionary<(SetupParam, Axle), string>();
        var steps = new Dictionary<(SetupParam, Axle), int>();
        var compounds = new HashSet<CompoundKind>();
        var capabilities = new Dictionary<(SetupParam, Axle), SetupCapabilityState>();

        foreach (var v in file.Values)
        {
            var name = v.Key[(v.Key.LastIndexOf('/') + 1)..];
            var shown = v.Shown ?? "";
            if (name.Equals("CompoundSetting", StringComparison.OrdinalIgnoreCase))
            {
                var kind = TyreCompounds.Classify(shown);
                if (kind != CompoundKind.Unknown) compounds.Add(kind);
                continue;
            }
            if (v.Param is not { } param) continue;

            bool fixedValue = shown.Length == 0
                              || shown.Equals("N/A", StringComparison.OrdinalIgnoreCase)
                              || shown.StartsWith("Non-adjustable", StringComparison.OrdinalIgnoreCase)
                              || shown.Equals("Fixed", StringComparison.OrdinalIgnoreCase);
            var axle = v.Axle;
            if (fixedValue)
            {
                if (shown.Length > 0) capabilities.TryAdd((param, axle), SetupCapabilityState.Fixed);
                continue;
            }
            // On its default the line is commented. Step 6 proves there are at least seven steps; step 0 may be the only
            // one ("//FWSetting=0//Standard" on LMU's pace car), so that alone does not make it adjustable.
            if (v.IsDefault && (!int.TryParse(v.Raw.Trim(), out int defaultStep) || defaultStep == 0)) continue;

            capabilities[(param, axle)] = SetupCapabilityState.Adjustable;
            adjustable.Add(param);
            // "Available" zegt alleen dat TC er is; de map-regel erna geeft de stand.
            bool informative = !shown.Equals("Available", StringComparison.OrdinalIgnoreCase);
            if (informative && (!current.TryGetValue((param, axle), out var had)
                                || had.Equals("Available", StringComparison.OrdinalIgnoreCase)))
                current[(param, axle)] = shown;
            // The step before the "//" ("PressureSetting=0//131 kPa": the lowest); the highest of the wheels on an axle
            if (informative && int.TryParse(v.Raw.Trim(), out int step))
                steps[(param, axle)] = Math.Max(step, steps.GetValueOrDefault((param, axle)));
        }

        var profile = new CarSetupProfile
        {
            Game = "Le Mans Ultimate", Car = car, CarClass = carClass,
            Adjustable = adjustable, Current = current, Steps = steps, Compounds = compounds,
            Verified = true, Source = "LMU-setupbestand", SourceKey = "ui.carlo.src.setup_file", SourceArgs = new[] { "LMU" },
        };
        SetupCapabilities.Apply(profile, SetupCapabilitySource.Game, capabilities);
        return profile;
    }

    /// <summary>De naam in het svm-bestand naar onze instelling (en as, als de naam die zegt).</summary>
    internal static SetupParam? SvmParam(string name, ref Axle axle)
    {
        var n = name.ToLowerInvariant();
        if (n.StartsWith("front")) axle = Axle.Front;
        else if (n.StartsWith("rear") && n != "rearbrakesetting" && n != "rearsplitsetting") axle = Axle.Rear;

        return n switch
        {
            "fwsetting" => FrontWing,
            "rwsetting" => RearWing,
            "waterradiatorsetting" or "oilradiatorsetting" => Radiator,
            "brakeductsetting" => SetAxle(ref axle, Axle.Front, BrakeDucts),
            "brakeductrearsetting" => SetAxle(ref axle, Axle.Rear, BrakeDucts),
            "frontantiswaysetting" or "rearantiswaysetting" => AntiRollBar,
            "fronttoeinsetting" or "reartoeinsetting" => Toe,
            "leftcastersetting" or "rightcastersetting" => Caster,
            "rearbrakesetting" => BrakeBias,
            "brakepressuresetting" => BrakePressure,
            "tcsetting" or "tractioncontrolmapsetting" => TractionControl,
            "abssetting" or "antilockbrakesystemmapsetting" => Abs,
            "enginebrakingmapsetting" => EngineBraking,
            // Regen- en motormap staan ook bij auto's zonder hybride op "0"; alleen het mengsel telt.
            "enginemixturesetting" => EngineMap,
            "finaldrivesetting" => FinalDrive,
            "diffpowersetting" => DiffPower,
            "diffcoastsetting" => DiffCoast,
            "diffpreloadsetting" => DiffPreload,
            "cambersetting" => Camber,
            "pressuresetting" => TyrePressure,
            "packersetting" => Packers,
            "springsetting" => Springs,
            "rideheightsetting" => RideHeight,
            "slowbumpsetting" => SlowBump,
            "fastbumpsetting" => FastBump,
            "slowreboundsetting" => SlowRebound,
            "fastreboundsetting" => FastRebound,
            _ when n.StartsWith("gear") && n.EndsWith("setting") && char.IsDigit(n[4]) => GearRatios,
            _ => null,
        };
    }

    private static SetupParam SetAxle(ref Axle axle, Axle to, SetupParam p) { axle = to; return p; }

    public static CarSetupProfile ParseAcIni(IEnumerable<string> lines, string carModel) =>
        FromAcIni(SetupFiles.Parse(Encoding.Latin1.GetBytes(string.Join("\n", lines)), SetupFormat.AcIni), carModel);

    public static CarSetupProfile FromAcIni(SetupFile file, string carModel)
    {
        var capabilities = new Dictionary<(SetupParam, Axle), SetupCapabilityState>();
        foreach (var v in file.Values)
            if (v.Param is { } p) capabilities[(p, v.Axle)] = SetupCapabilityState.Adjustable;

        var profile = new CarSetupProfile
        {
            Game = "Assetto Corsa", Car = carModel, CarClass = "",
            Verified = true, Source = "AC-setupbestand", SourceKey = "ui.carlo.src.setup_file", SourceArgs = new[] { "AC" },
        };
        SetupCapabilities.Apply(profile, SetupCapabilitySource.Game, capabilities);
        return profile;
    }

    internal static SetupParam? AcParam(string key)
    {
        if (key.StartsWith("PRESSURE_")) return TyrePressure;
        if (key.StartsWith("CAMBER_")) return Camber;
        if (key.StartsWith("TOE_OUT_")) return Toe;
        if (key.StartsWith("SPRING_RATE_")) return Springs;
        if (key.StartsWith("ARB_")) return AntiRollBar;
        if (key.StartsWith("DAMP_FAST_BUMP")) return FastBump;
        if (key.StartsWith("DAMP_FAST_REBOUND")) return FastRebound;
        if (key.StartsWith("DAMP_BUMP")) return SlowBump;
        if (key.StartsWith("DAMP_REBOUND")) return SlowRebound;
        if (key.StartsWith("ROD_LENGTH") || key.StartsWith("RIDE_HEIGHT")) return RideHeight;
        if (key.StartsWith("PACKER_RANGE") || key.StartsWith("BUMPSTOP")) return Packers;
        if (key == "WING_1") return FrontWing;
        if (key.StartsWith("WING_")) return RearWing;
        if (key == "FRONT_BIAS") return BrakeBias;
        if (key == "BRAKE_POWER_MULT") return BrakePressure;
        if (key == "DIFF_POWER") return DiffPower;
        if (key == "DIFF_COAST") return DiffCoast;
        if (key == "DIFF_PRELOAD") return DiffPreload;
        if (key == "FINAL_RATIO") return FinalDrive;
        if (key.StartsWith("INTERNAL_GEAR_")) return GearRatios;
        if (key == "TRACTION_CONTROL") return TractionControl;
        if (key == "ABS") return Abs;
        if (key.StartsWith("TURBO_") || key == "ENGINE_LIMITER") return EngineMap;
        return null;
    }
}
