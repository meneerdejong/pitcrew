using static PitCrewSharp.Core.Setup.Axle;
using static PitCrewSharp.Core.Setup.SetupParam;

namespace PitCrewSharp.Core.Setup;

/// <summary>
/// One line of the car's setup options on Carlo's tab: a setting, the axle, the name this game gives it, and where the game's
/// garage has it: the page (<paramref name="Page"/>, a tab above the lines) and the part of that page (<paramref name="Section"/>,
/// a small heading; empty: none). Keys of the localisation (ui.setup.page.*, ui.setup.section.*).
/// </summary>
public sealed record SetupOptionRow(SetupParam Param, Axle Axle, string LabelKey, string Page = "", string Section = "");

/// <summary>
/// What the line shows: whether this car has the setting (the tick), the lowest and highest step the driver typed (as the
/// garage shows them: "-3.5", "1.50 bar", "5"), and where it stands now when PitCrew knows (the game's setup screen or
/// setup file).
/// </summary>
public sealed record SetupOptionState(SetupOptionRow Row, bool Available, string Low, string High, string? Current);

/// <summary>
/// The setup options at the bottom of Carlo's tab (22 November 2026, the owner after laps in AMS2): per game the settings
/// its garage has, under the names it uses (AMS2 says bump stop where LMU says packers), each with a tick the driver takes
/// off when this car does not have it, and the lowest and highest step typed in (a slider first, the same evening; the
/// owner wanted the real limits). The tick is the driver's own word on the setting (SetupCapabilitySource.Own, which nothing
/// overrules); a setting whose current value is on its lowest or highest step is Carlo's "on its minimum/maximum"
/// (SetupLimit), so he never asks for a step that is not there. Kept per car in carlo_setup_overrides.json (SetupOverrides).
/// </summary>
public static class SetupOptions
{
    public static string DefaultLabel(SetupParam p) =>
        "ui.setup.param." + System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(p.ToString());

    private static readonly Axle[] FR = { Front, Rear };
    private static readonly Axle[] B = { Both };

    /// <summary>The settings of one part of a page of the garage, in the order the garage lists them.</summary>
    private static IEnumerable<SetupOptionRow> On(string page, string section, params (SetupParam P, Axle[] Axles, string? Label)[] items) =>
        items.SelectMany(i => i.Axles.Select(a => new SetupOptionRow(i.P, a, i.Label ?? DefaultLabel(i.P),
            "ui.setup.page." + page, section.Length == 0 ? "" : "ui.setup.section." + section)));

    /// <summary>A setting a game has on its front page for the front axle and on its rear page for the rear one.</summary>
    private static IEnumerable<SetupOptionRow> PerAxle(params (SetupParam P, string? Label)[] items) =>
        new[] { (Front, "front"), (Rear, "rear") }.SelectMany(side => items.Select(i =>
            new SetupOptionRow(i.P, side.Item1, i.Label ?? DefaultLabel(i.P), "ui.setup.page." + side.Item2)));

    // The garage of AMS2: three pages (22 November 2026, from the owner's screens of the Ginetta G58 and F-Ultimate).
    // Tyres / Brakes / Chassis; Suspension (front and rear side by side, with the third spring); Drivetrain (differentials,
    // engine, electronics, gear ratios). The quick setup page repeats some of these and is not a page of its own here.
    private static readonly SetupOptionRow[] Ams2 = new[]
    {
        On("tyres_brakes_chassis", "tyres", (TyrePressure, FR, null)),
        On("tyres_brakes_chassis", "brakes", (BrakePressure, B, null), (BrakeBias, B, null), (BrakeDucts, FR, null)),
        On("tyres_brakes_chassis", "chassis", (FrontWing, B, "ui.setup.param.front_downforce"), (RearWing, B, "ui.setup.param.rear_downforce")),
        On("suspension", "", (SteeringLock, B, null), (Caster, B, null), (Camber, FR, null), (Toe, FR, null),
            (RideHeight, FR, null), (Springs, FR, null), (AntiRollBar, FR, null), (Packers, FR, "ui.setup.param.bump_stop")),
        On("suspension", "dampers", (SlowBump, FR, null), (SlowRebound, FR, null), (FastBump, FR, null), (FastRebound, FR, null)),
        On("suspension", "third_spring", (ThirdSpring, FR, null), (ThirdBumpStop, FR, null), (ThirdSlowBump, FR, null),
            (ThirdSlowRebound, FR, null), (ThirdFastBump, FR, null), (ThirdFastRebound, FR, null)),
        On("drivetrain", "differential", (DiffPower, B, null), (DiffCoast, B, null), (DiffPreload, B, null), (DiffClutches, B, null)),
        On("drivetrain", "engine", (EngineMap, B, "ui.setup.param.fuel_map"), (BoostPressure, B, null), (Radiator, B, null), (EngineBraking, B, null)),
        On("drivetrain", "electronics", (TractionControl, B, null), (Abs, B, null)),
        On("drivetrain", "gears", (FinalDrive, B, null), (GearRatios, B, null)),
    }.SelectMany(x => x).ToArray();

    // RaceRoom's garage: GENERAL, FRONT, REAR, ELECTRONICS, DRIVELINE (22 November 2026, the owner's screens of the KTM
    // X-Bow GT2 and the BMW M4 GT3 DTM).
    private static readonly SetupOptionRow[] RaceRoom = new[]
    {
        On("general", "", (BrakeBias, B, null), (BrakePressure, B, null)),
        PerAxle((TyrePressure, null), (Camber, null), (Toe, null), (Springs, null), (AntiRollBar, null), (RideHeight, null),
            (SlowBump, null), (SlowRebound, null), (FastBump, null), (FastRebound, null)),
        On("front", "", (FrontWing, B, "ui.setup.param.front_downforce")),
        On("rear", "", (RearWing, B, "ui.setup.param.wing_angle")),
        On("electronics", "", (TractionControl, B, null), (Abs, FR, null)),
        On("driveline", "", (EngineBraking, B, null), (EngineMap, B, null), (DiffPreload, B, null), (FinalDrive, B, null), (GearRatios, B, null)),
    }.SelectMany(x => x).ToArray();

    /// <summary>Every other game: the settings Carlo advises on, on pages by what they do.</summary>
    private static readonly SetupOptionRow[] Common = new[]
    {
        On("tyres_alignment", "", (TyrePressure, FR, null), (Camber, FR, null), (Toe, FR, null), (Caster, B, null)),
        On("suspension", "", (Springs, FR, null), (AntiRollBar, FR, null), (RideHeight, FR, null), (Packers, FR, null)),
        On("suspension", "dampers", (SlowBump, FR, null), (SlowRebound, FR, null), (FastBump, FR, null), (FastRebound, FR, null)),
        On("aero_brakes", "", (FrontWing, B, null), (RearWing, B, null), (BrakeBias, B, null), (BrakePressure, B, null),
            (BrakeDucts, FR, null), (Radiator, B, null)),
        On("drivetrain", "", (DiffPower, B, null), (DiffCoast, B, null), (DiffPreload, B, null), (FinalDrive, B, null), (GearRatios, B, null),
            (TractionControl, B, null), (Abs, B, null), (EngineBraking, B, null), (EngineMap, B, null)),
    }.SelectMany(x => x).ToArray();

    /// <summary>The pages of the lines, in order.</summary>
    public static IReadOnlyList<string> Pages(IEnumerable<SetupOptionRow> rows) => rows.Select(r => r.Page).Distinct().ToList();

    public static IReadOnlyList<SetupOptionRow> For(string game) =>
        SetupCatalog.IsAms2(game) ? Ams2 : SetupCatalog.IsRaceRoom(game) ? RaceRoom : Common;

    /// <summary>The lines for this car as Carlo sees it now, with what the driver set before.</summary>
    public static IReadOnlyList<SetupOptionState> Read(CarSetupProfile car, string game, string overridesPath)
    {
        var (lows, highs) = SetupOverrides.Ranges(overridesPath, car.Car);
        return For(game).Select(row =>
        {
            var key = SetupOverrides.Key(row.Param, row.Axle);
            return new SetupOptionState(row, Available(car, row), lows.GetValueOrDefault(key, ""), highs.GetValueOrDefault(key, ""),
                Current(car, row));
        }).ToList();
    }

    /// <summary>What the game says the setting is on now (the setup screen, the setup file), for one axle or the car.</summary>
    public static string? Current(CarSetupProfile car, SetupOptionRow row) =>
        car.Current.TryGetValue((row.Param, row.Axle), out var v) ? v
        : row.Axle == Both && car.Current.TryGetValue((row.Param, Front), out v) ? v
        : car.Current.TryGetValue((row.Param, Both), out v) ? v : null;

    /// <summary>The first number in a value as the garage writes it ("-2.6 deg", "1.70 bar", "55.0 / 45.0", "8"), or null.</summary>
    public static double? Number(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(text.Replace(',', '.'), @"-?\d+(\.\d+)?");
        return m.Success && double.TryParse(m.Value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    /// <summary>
    /// The setting on its lowest or highest step: the current value equal to the low or the high the driver typed (to a
    /// thousandth), else none. Unknown when either is missing.
    /// </summary>
    public static SetupLimit? LimitAt(string? current, string low, string high)
    {
        if (Number(current) is not double now) return null;
        if (Number(low) is double lo && Math.Abs(now - lo) < 0.0005) return SetupLimit.AtMin;
        if (Number(high) is double hi && Math.Abs(now - hi) < 0.0005) return SetupLimit.AtMax;
        return null;
    }

    private static SetupLimit? Limit(CarSetupProfile car, SetupOptionRow row) =>
        car.Limits.TryGetValue((row.Param, row.Axle), out var l) ? l
        : car.Limits.TryGetValue((row.Param, Both), out l) ? l : null;

    /// <summary>The car has it: in its list, and not fixed on this axle by any evidence or by the driver.</summary>
    public static bool Available(CarSetupProfile car, SetupOptionRow row)
    {
        if (!car.Has(row.Param)) return false;
        if (Limit(car, row) == SetupLimit.Fixed) return false;
        var axles = row.Axle == Both ? SetupCapabilities.Axles(row.Param).ToArray() : new[] { row.Axle };
        return axles.Any(a => SetupCapabilities.Evidence(car, row.Param, a).State != SetupCapabilityState.Fixed);
    }

}
