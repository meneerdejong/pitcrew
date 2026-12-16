// Writes what the C# (PitCrew.Core) gives for the cases the Rust tests of `setup` and `strategy` run: golden.txt here
// and in ../../strategy/testdata. Every section ("== name") is compared line for line by a Rust test that makes the
// same calls. Not part of any build; to run it again, put it in a console project that references PitCrew.Core:
//
//   <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
//     <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
//     <ItemGroup><Compile Include="<repo>/rust/crates/pitcrew-core/src/setup/testdata/GoldenGenerator.cs" />
//     <ProjectReference Include="<repo>/PitCrew.Core/PitCrew.Core.csproj" /></ItemGroup></Project>
//
//   dotnet run -- <repo>
using System.Globalization;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.Setup.Files;
using PitCrewSharp.Core.Setup.Screen;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Core.Strategy;

var repo = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
var setupData = Path.Combine(repo, "rust", "crates", "pitcrew-core", "src", "setup", "testdata");
var strategyData = Path.Combine(repo, "rust", "crates", "pitcrew-core", "src", "strategy", "testdata");
var inv = CultureInfo.InvariantCulture;
var o = new StringBuilder();
void H(string name) => o.Append("== ").Append(name).Append('\n');
void L(string line) => o.Append(line).Append('\n');
string R(float v) => v.ToString("R", inv);
string RD(double v) => v.ToString("R", inv);
string B(bool b) => b ? "true" : "false";
var temp = Path.Combine(Path.GetTempPath(), "pitcrew-golden-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temp);

// ───────────────────────────────────────────── strategy ─────────────────────────────────────────────

List<RacePlan> Plans() => new()
{
    new RacePlan(),
    new RacePlan { Laps = 25 },
    new RacePlan
    {
        LengthKind = RaceLength.Minutes, Minutes = 30, ExtraLap = true, FuelMultiplier = 2f, TyreWearMultiplier = 3f,
        RefuellingAllowed = false, MandatoryStops = 2, MandatoryTyreChange = true, FormationLap = true,
        Weather = WeatherForecast.RainExpected, WeatherChangeLap = 12, Source = "handmatig", MadeFor = "ams2|spa|gp",
        MadeAt = new DateTime(2026, 11, 11, 20, 15, 30, DateTimeKind.Utc).AddTicks(1234567),
    },
    new RacePlan { Laps = 10, FuelMultiplier = 0f, TyreWearMultiplier = 0f, MandatoryStops = 1, Weather = WeatherForecast.Wet },
    new RacePlan { Laps = 40, FuelMultiplier = 1.5f, TyreWearMultiplier = 0.25f, Weather = WeatherForecast.DryingExpected, ReserveLaps = 0.5f },
    new RacePlan { LengthKind = RaceLength.Minutes, Minutes = 45, Laps = 99, Weather = WeatherForecast.DryingExpected, WeatherChangeLap = 9 },
    new RacePlan { LengthKind = RaceLength.Minutes, Laps = 20, Weather = WeatherForecast.RainExpected },
    new RacePlan { Laps = 5, FuelMultiplier = 1.25f, TyreWearMultiplier = 1.05f },
};

H("race plan describe");
foreach (var p in Plans()) L(p.Describe());
H("race plan json");
foreach (var p in Plans()) L(JsonSerializer.Serialize(p));
H("race plan for race");
{
    var here = RacePlan.RaceKey(" AMS2 ", "Spa", "GP");
    var later = new DateTime(2026, 11, 12, 8, 0, 0, DateTimeKind.Utc);
    var cases = Plans();
    cases.Add(new RacePlan { Laps = 10, MandatoryStops = 1, Source = "handmatig" });
    cases.Add(new RacePlan { Laps = 10, Source = "handmatig", MadeAt = later });
    cases.Add(new RacePlan { Laps = 10, Source = "handmatig", MadeFor = "AMS2|Spa|GP", MadeAt = later });
    cases.Add(new RacePlan { FuelMultiplier = 2f, Source = "handmatig", MadeFor = "lmu|monza|" });
    cases.Add(new RacePlan { Laps = 10, Source = "kampioenschap ronde 3" });
    foreach (var plan in cases)
        foreach (var race in new[] { here, "lmu|monza|" })
        {
            var result = plan.ForRace(race, out bool changed, out bool dropped);
            L($"{B(plan.IsForAnotherRace(race))} {B(changed)} {B(dropped)} | {result.Describe()} | {result.MadeFor} | {JsonSerializer.Serialize(result.MadeAt).Trim('"')}");
        }
}

H("strategy");
{
    var soft = CompoundKind.Soft; var medium = CompoundKind.Medium; var hard = CompoundKind.Hard;
    var inputs = new (string, StrategyInput)[]
    {
        ("25 laps, 2.4 l, tank 100", new StrategyInput { TotalLaps = 25, LitresPerLap = 2.4f, TankCapacity = 100 }),
        ("60 laps, 3.0 l, tank 100", new StrategyInput { TotalLaps = 60, LitresPerLap = 3.0f, TankCapacity = 100 }),
        ("100 laps, tyres 1% a lap", new StrategyInput { TotalLaps = 100, LitresPerLap = 3.0f, TankCapacity = 100, TyreWearPerLap = 0.01f, Compound = medium, DryCompounds = new[] { soft, medium, hard } }),
        ("40 laps, no refuelling", new StrategyInput { TotalLaps = 40, LitresPerLap = 2.6f, TankCapacity = 100, RefuellingAllowed = false }),
        ("20 laps, one mandatory stop with tyres", new StrategyInput { TotalLaps = 20, LitresPerLap = 2f, TankCapacity = 100, MandatoryStopsLeft = 1, MandatoryTyreChange = true, Compound = medium, DryCompounds = new[] { soft, medium } }),
        ("25 laps, rain around lap 12", new StrategyInput { TotalLaps = 25, LitresPerLap = 2.4f, TankCapacity = 100, WeatherChangeLap = 12, TurnsWet = true }),
        ("live: 9.4 of 25 done, 34 l", new StrategyInput { TotalLaps = 25, Progress = 9.4f, FuelNow = 34, LitresPerLap = 2.4f, TankCapacity = 100 }),
        ("live: forced stop lap 9 for wets", new StrategyInput { TotalLaps = 25, Progress = 7.3f, FuelNow = 60, LitresPerLap = 4f, TankCapacity = 100, ForcedStopLap = 9, ForcedStopReason = StopReason.Weather, ForcedCompound = CompoundKind.Wet }),
        ("splash and dash", new StrategyInput { TotalLaps = 30, LitresPerLap = 3f, TankCapacity = 75 }),
        ("a few tenths short with a mandatory stop", new StrategyInput { TotalLaps = 22, LitresPerLap = 4.4f, TankCapacity = 95, MandatoryStopsLeft = 1 }),
        ("three mandatory stops", new StrategyInput { TotalLaps = 30, LitresPerLap = 2f, TankCapacity = 100, MandatoryStopsLeft = 3, MandatoryTyreChange = true, TyreWearPerLap = 0.02f, Compound = soft, DryCompounds = new[] { soft, hard } }),
        ("tyres give out before the fuel", new StrategyInput { TotalLaps = 50, LitresPerLap = 1.5f, TankCapacity = 120, TyreWearPerLap = 0.03f, TyreWearNow = 0.1f, Compound = soft, DryCompounds = new[] { soft, medium, hard } }),
        ("drying from a wet start", new StrategyInput { TotalLaps = 35, LitresPerLap = 2.8f, TankCapacity = 60, WetNow = true, WeatherChangeLap = 10, TurnsWet = false, Compound = CompoundKind.Wet, DryCompounds = new[] { medium, hard }, TyreWearPerLap = 0.012f }),
        ("no tank size known", new StrategyInput { TotalLaps = 18, LitresPerLap = 3.3f, PreStartLitres = 2.5f }),
        ("timed race, 27.4 laps, formation lap", new StrategyInput { TotalLaps = 27.4f, LitresPerLap = 3.65f, TankCapacity = 65, PreStartLitres = 3f, ReserveLaps = 1.5f }),
        ("live: almost home", new StrategyInput { TotalLaps = 20, Progress = 19.995f, FuelNow = 3, LitresPerLap = 2f, TankCapacity = 50 }),
        ("live: short without refuelling", new StrategyInput { TotalLaps = 20, Progress = 12.5f, FuelNow = 14, LitresPerLap = 2.2f, TankCapacity = 50, RefuellingAllowed = false }),
        ("live: forced stop without a tyre, rain forecast in the same lap", new StrategyInput { TotalLaps = 40, Progress = 10.2f, FuelNow = 30, LitresPerLap = 2.5f, TankCapacity = 80, ForcedStopLap = 15, WeatherChangeLap = 15, TurnsWet = true, WetCompound = CompoundKind.Inter, TyreWearPerLap = 0.015f, TyreWearNow = 0.2f, Compound = medium, DryCompounds = new[] { medium } }),
        ("live: forced stop and rain later", new StrategyInput { TotalLaps = 40, Progress = 10.2f, FuelNow = 30, LitresPerLap = 2.5f, TankCapacity = 80, ForcedStopLap = 12, ForcedStopReason = StopReason.Tyres, WeatherChangeLap = 25, TurnsWet = true, TyreWearPerLap = 0.015f, TyreWearNow = 0.2f, Compound = hard, DryCompounds = new[] { soft, medium, hard } }),
        ("live: on wets, no dry tyres known", new StrategyInput { TotalLaps = 30, Progress = 3f, FuelNow = 20, LitresPerLap = 3f, TankCapacity = 45, WetNow = true, WeatherChangeLap = 8, Compound = CompoundKind.Wet }),
        ("long race, small tank, fast wear", new StrategyInput { TotalLaps = 120, LitresPerLap = 4.1f, TankCapacity = 55, TyreWearPerLap = 0.021f, Compound = medium, DryCompounds = new[] { hard, medium, soft }, MandatoryStopsLeft = 2 }),
        ("no race at all", new StrategyInput { LitresPerLap = 2f, TankCapacity = 50 }),
    };
    foreach (var (title, input) in inputs)
    {
        var p = StrategyCalculator.Plan(input);
        L($"{title}: need {R(p.LitresToFinish)} start {R(p.StartFuel)} margin {R(p.MarginAtFlag)} short {R(p.LitresShortWithoutStop)} save {R(p.FuelSavePerLap)} togo {R(p.LapsToGo)} wear {R(p.TyreWearAtFlag)} pre {B(p.PreRace)}");
        foreach (var s in p.Stops)
            L($"  stop {s.Lap} ({s.Reason}) arrive {R(s.FuelOnArrival)} add {R(s.FuelToAdd)} tyres {B(s.ChangeTyres)} {s.Compound}");
    }
}
Directory.CreateDirectory(strategyData);
File.WriteAllText(Path.Combine(strategyData, "golden.txt"), o.ToString());
o.Clear();

// ───────────────────────────────────────────── numbers ─────────────────────────────────────────────

var floats = new[] { 34000f, 8800f, 14.6f, 0.35f, 75f, 100f, 1e6f, 1e7f, 1.5e8f, 123456790f, 1e9f, 1e10f, 3.4e38f, 16777216f,
    1.2345678e-7f, 0.0001f, 0.00001f, 0.00012345f, -0.5f, 0f, -0f, 1.0e-3f };
var doubles = new[] { -30.0, 1.3, 6500.0, 0.0, 70.0, -3.5722627639770508, 1e14, 1e15, 1e16, 1e17, 1.5e17, 0.001, 0.0001, 0.00001,
    1.5e-7, 123456.789, 28.0, 0.1, 1.0 / 3.0, -0.0 };
var fixedCases = new (double, int)[] { (0.25, 1), (0.35, 1), (0.05, 1), (0.15, 1), (0.45, 1), (2.5, 0), (0.5, 0), (1.5, 0), (3.5, 0), (-0.04, 1),
    (-0.05, 1), (0.125, 2), (0.375, 2), (1.005, 2), (12.0, 1), (-3.46, 1), (999.95, 1), (0.0, 1), (4000.4, 0),
    (4000.5, 0), (4001.5, 0), (-0.5, 0), (0.999, 2), (7.25, 1), (7.75, 1), (1e15, 2) };
H("float R"); foreach (var v in floats) L(R(v));
H("double R"); foreach (var v in doubles) L(RD(v));
H("double F"); foreach (var (v, d) in fixedCases) L(v.ToString("F" + d, inv));
H("float F"); foreach (var (v, d) in fixedCases) L(((float)v).ToString("F" + d, inv));

// ───────────────────────────────────────────── capabilities, catalog ─────────────────────────────────────────────

H("capability seed");
foreach (var (game, name, cls) in new[] { ("RaceRoom", "BMW M4 GT3 DTM", "DTM 2024"), ("AMS2", "Formula Ultimate Hybrid Gen3", "F-Ultimate_Gen2"),
    ("AMS2", "Ginetta G58 Gen2", "P1Gen2"), ("AMS2", "Audi R8 LMS GT3", "GT3"), ("AMS2", "Audi R8 LMS GT3", "GT4") })
{
    var seed = SetupCapabilitySeed.For(SetupCapabilityCar.From(game, name, cls)!.Value);
    var items = seed.OrderBy(kv => kv.Key.Item1).ThenBy(kv => kv.Key.Item2).Select(kv => $"{kv.Key.Item1}/{kv.Key.Item2}={kv.Value}");
    L($"{name}: {seed.Count} {string.Join(" ", items)}");
}

string Names<T>(IEnumerable<T> items) => string.Join(",", items.OrderBy(x => x));

H("catalog");
foreach (var (game, cls, abs, tc) in new (string, string, bool, bool)[]
{
    ("Automobilista 2", "GT3", false, false), ("AMS2", "gt3_gen2", false, false), ("Automobilista 2", "F-Hitech_Gen2_HD", false, false),
    ("Automobilista 2", "F-Vee", true, true), ("Automobilista 2", "F-Vee_Gen2", false, false), ("Automobilista 2", "F-Ultimate_Gen2", false, false),
    ("Automobilista 2", "F-Classic_Gen1", false, false), ("Automobilista 2", "F-3", false, false), ("Automobilista 2", "GT1", false, false),
    ("Automobilista 2", "LMDh", false, false), ("Automobilista 2", "P1Gen2", false, false), ("Automobilista 2", "P1", false, false),
    ("Automobilista 2", "Group C", false, false), ("Automobilista 2", "StockCarV8_2024", false, false), ("Automobilista 2", "Group A", false, false),
    ("Automobilista 2", "Carrera Cup", false, false), ("Automobilista 2", "super trofeo", false, false), ("Automobilista 2", "G55Supercup", false, false),
    ("Automobilista 2", "SuperKart", false, false), ("Automobilista 2", "Kart125cc", false, false), ("Automobilista 2", "Hypercars", false, false),
    ("Automobilista 2", "RX", false, false), ("Automobilista 2", "Something new", false, false), ("Automobilista 2", "", false, true),
    ("Le Mans Ultimate", "Hypercar", false, false), ("LMU", "LMP2 (WEC)", false, false), ("Le Mans Ultimate", "LMP3", false, false),
    ("Le Mans Ultimate", "LMGT3", false, false), ("Le Mans Ultimate", "Safety", false, false), ("Assetto Corsa", "", false, false),
    ("AC", "street", true, false), ("Assetto Corsa Competizione", "GT3", false, false), ("Assetto Corsa EVO", "", false, false),
    ("RaceRoom Racing Experience", "GTR 3", false, false), ("RaceRoom Racing Experience", "FR X-22 Cup", false, false),
    ("RaceRoom Racing Experience", "Porsche 992 GT3 Cup", false, false), ("R3E", "DTM 2024", false, false), ("RR", "DTM 2016", false, false),
    ("RaceRoom Racing Experience", "DTM 1992", false, false), ("RaceRoom Racing Experience", "DTM Esports 2022", false, false),
    ("RaceRoom Racing Experience", "Touring Cars Cup", false, false), ("RaceRoom Racing Experience", "WTCR 2022", false, false),
    ("RaceRoom Racing Experience", "Group C", false, false), ("RaceRoom Racing Experience", "P1", false, false),
    ("RaceRoom Racing Experience", "P2", false, false), ("RaceRoom Racing Experience", "P3", false, false),
    ("RaceRoom Racing Experience", "Daytona Prototype DPi", false, false), ("RaceRoom Racing Experience", "GTO Classics", false, false),
    ("RaceRoom Racing Experience", "ADAC GT Masters 2021", false, false), ("RaceRoom Racing Experience", "GT2", false, false),
    ("RaceRoom Racing Experience", "GTE", false, false), ("RaceRoom Racing Experience", "KTM GTX", false, false),
    ("RaceRoom Racing Experience", "Volkswagen ID. R", false, false), ("RaceRoom Racing Experience", "Crosslé 90F", false, false),
    ("RaceRoom Racing Experience", "Tatuus F4", false, false), ("RaceRoom Racing Experience", "FR US Cup", false, false),
    ("RaceRoom Racing Experience", "Hypercars", false, false), ("RaceRoom Racing Experience", "Mercedes-AMG Motorsport 190E", false, false),
    ("RaceRoom Racing Experience", "RaceRoom Esports", false, false), ("RaceRoom Racing Experience", "Praga R1", false, false),
    ("RaceRoom Racing Experience", "Hillclimb Icons", false, false), ("RaceRoom Racing Experience", "Truck Racing", false, false),
    ("RaceRoom Racing Experience", "  ", false, false), ("RaceRoom Racing Experience", "Unheard of", false, false),
    ("BeamNG.drive", "", false, false), ("Richard Burns Rally", "WRC", true, true),
})
{
    var p = SetupCatalog.For(game, "car", cls, telemetryHasAbs: abs, telemetryHasTc: tc);
    L($"{game}|{cls}: {p.Source} | {p.SourceKey} [{string.Join(";", p.SourceArgs)}] | {Names(p.Adjustable)} | carbon {B(SetupCatalog.HasCarbonBrakes(game, cls))}");
}

// ───────────────────────────────────────────── overrides, options ─────────────────────────────────────────────

{
    var path = Path.Combine(temp, "carlo_setup_overrides.json");
    var car = "Ginetta G58 Gen2";
    SetupOverrides.Remember(path, car, SetupLimit.AtMax, false, new[] { (SetupParam.Camber, Axle.Rear), (SetupParam.Camber, Axle.Front) });
    SetupOverrides.Remember(path, car, SetupLimit.Fixed, false, new[] { (SetupParam.TractionControl, Axle.Both) });
    SetupOverrides.Remember(path, car, SetupLimit.Fixed, false, new[] { (SetupParam.Toe, Axle.Rear) });
    SetupOverrides.Remember(path, car, null, true, new[] { (SetupParam.RearWing, Axle.Both) });
    SetupOverrides.SetOption(path, car, SetupParam.AntiRollBar, Axle.Rear, false, "", "");
    SetupOverrides.SetOption(path, car, SetupParam.TyrePressure, Axle.Front, true, " 1.40 bar ", "2.20 bar");
    SetupOverrides.SetOption(path, car, SetupParam.Toe, Axle.Rear, true, "-0.5", "");
    SetupOverrides.SetOption(path, "Férrari <488> & 'co'", SetupParam.Abs, Axle.Both, true, "1", new string('9', 45));
    SetupOverrides.Remember(path, "GT3", null, true, new[] { (SetupParam.Abs, Axle.Both) });
    H("overrides file");
    foreach (var line in File.ReadAllLines(path)) L(line);

    var profile = new CarSetupProfile { Car = car, CarClass = "gt3", Adjustable = { SetupParam.Camber, SetupParam.TractionControl, SetupParam.Toe } };
    SetupOverrides.Apply(profile, path);
    SetupOverrides.ApplyOptions(profile, path);
    H("overrides applied");
    L(Names(profile.Adjustable));
    L(string.Join(" ", profile.Limits.Select(kv => $"{kv.Key.Item1}:{kv.Key.Item2}={kv.Value}")));
    L(string.Join(" ", profile.Capabilities.Select(kv => $"{kv.Key.Item1}:{kv.Key.Item2}={kv.Value.State}/{kv.Value.Source}")));
}

H("options rows");
foreach (var game in new[] { "Automobilista 2", "RaceRoom Racing Experience", "Le Mans Ultimate" })
{
    var rows = SetupOptions.For(game);
    L($"{game}: {rows.Count} rows, pages {string.Join(" ", SetupOptions.Pages(rows))}");
    foreach (var r in rows) L($"  {r.Param}/{r.Axle} {r.LabelKey} | {r.Page} | {r.Section}");
}

// ───────────────────────────────────────────── grip ─────────────────────────────────────────────

H("grip envelope");
{
    var rng = new Lcg(7);
    GripEnvelope GripStint(int laps, float medium, float fast, float braking, float noise)
    {
        var e = new GripEnvelope();
        for (int lap = 1; lap <= laps + 1; lap++)
        {
            float k = 1f + noise * (rng.Next() * 2f - 1f);
            for (int i = 0; i < 200; i++)
            {
                float f = 0.6f + 0.4f * i / 199f;
                e.Add(lap, 130f / 3.6f, medium * k * f, 0, 0);
                e.Add(lap, 200f / 3.6f, -fast * k * f, 0, 0);
                e.Add(lap, 150f / 3.6f, 1, braking * k * f, 0.8f);
            }
        }
        return e;
    }
    string Show(string name, GripEnvelope e) =>
        $"{name}: " + string.Join(" | ", Enum.GetValues<GripBand>().Select(b => $"{b} {e.Laps(b)} {R(e.Value(b))} {R(e.Spread(b))}"));
    string ShowCompare(string name, GripEnvelope x, GripEnvelope y, GripBand[]? bands = null)
    {
        var shifts = GripEnvelope.Compare(x, y, out float unclear, bands);
        return $"{name}: unclear {R(unclear)} [{string.Join("; ", shifts.Select(s => $"{s.Band} {R(s.Percent)} {R(s.Noise)}"))}]";
    }
    var a = GripStint(6, 18f, 17f, 15f, 0.005f);
    var more = GripStint(6, 18f * 1.05f, 17f, 15f, 0.005f);
    var little = GripStint(6, 18f * 1.03f, 17f, 15f, 0.005f);
    var same = GripStint(6, 18f, 17f, 15f, 0.005f);
    var noisyA = GripStint(6, 18f, 17f, 15f, 0.08f);
    var noisyB = GripStint(6, 18f * 1.04f, 17f, 15f, 0.08f);
    var brakes = GripStint(6, 18f, 17f, 15f * 1.1f, 0.005f);
    var shortStint = GripStint(3, 18f, 17f, 15f, 0.005f);
    var allBetter = GripStint(8, 18f * 1.2f, 17f * 1.1f, 15f * 1.3f, 0.01f);
    var corners = new[] { GripBand.Slow, GripBand.Medium, GripBand.Fast };
    L(Show("a", a)); L(Show("more", more)); L(Show("noisy a", noisyA)); L(Show("short", shortStint));
    L(ShowCompare("more", a, more)); L(ShowCompare("little", a, little)); L(ShowCompare("same", a, same));
    L(ShowCompare("noisy", noisyA, noisyB)); L(ShowCompare("brakes, corners only", a, brakes, corners));
    L(ShowCompare("brakes", a, brakes)); L(ShowCompare("short", shortStint, more)); L(ShowCompare("all better", a, allBetter));
    L(ShowCompare("all worse", allBetter, a));
}

H("tyre grip stats");
{
    var tyres = new TyreGripStats();
    for (int i = 0; i < 100; i++)
    {
        tyres.Add(new[] { 0f, 0f, 0f, 0f }, new[] { 4000f, 4000f, 4500f, 4500f }, new[] { -3.5f, -3.4f, -2.2f, -2.1f }, 0.3f, 0f, 1f, 0f, 0.05f);
        tyres.Add(new[] { 5f, 5f, 3f, 3f }, new[] { 7000f, 1500f, 7500f, 2000f }, new[] { -0.8f, -5.5f, -0.5f, -4f }, 14f, 0.2f, 0.4f, 0f, 0.05f);
        tyres.Add(new[] { -5f, -5f, -3f, -3f }, new[] { 1500f, 7000f, 2000f, 7500f }, new[] { -5.5f, -0.8f, -4f, -0.5f }, -14f, -0.2f, 0.4f, 0f, 0.05f);
    }
    var slipOnly = new TyreGripStats();
    for (int i = 0; i < 10; i++) slipOnly.Add(new[] { 2f, -2.5f, 1f, 1.5f }, new float[4], new float[3], 9f, 0.1f, 0.5f, 0f, 0.05f);
    var wideOpen = new TyreGripStats();
    for (int i = 0; i < 40; i++)
    {
        wideOpen.Add(new[] { 2f, -2.5f, 1f, 1.5f }, null, null, 9f, 0.1f, 0.95f, 0f, 0.05f);
        wideOpen.Add(new[] { 2f, -2.5f, 1f, 1.5f }, null, null, 9f, 0.1f, 0.5f, 0f, 0.05f);
    }
    L(tyres.Describe()); L(slipOnly.Describe()); L(wideOpen.Describe());
}

H("grip channels");
{
    TelemetryData Frame(float lat, float steer, float[]? slip, float[]? load, float[]? camber) => new()
    {
        GameState = GameState.IngamePlaying, Speed = 40, CarName = "GT3", TrackName = "Zandvoort", Steering = steer,
        LocalAcceleration = new[] { lat, 0f, 0f }, TyreSlipAngle = slip, TyreLoad = load, TyreCamber = camber,
    };
    var probe = new GripChannels();
    for (int i = 0; i < 200; i++) probe.Add("ACC", Frame(0.2f, 0f, new[] { 0.1f, 0.1f, 0.1f, 0.1f }, new float[4], null));
    for (int i = 0; i < GripChannels.CorneringFrames; i++)
        probe.Add("ACC", Frame(i % 2 == 0 ? 12f : -12f, 0.2f, new[] { 4f, -4f, 3f, -3f }, new float[4], null));
    var ams2 = new GripChannels();
    for (int i = 0; i < GripChannels.CorneringFrames; i++)
    {
        var f = Frame(i % 2 == 0 ? 12f : -12f, 0.2f, null, null, null);
        f.TyreSlipSpeed = new float[4]; f.TyreGrip = new float[4]; f.TyreLateralStiffness = new float[4];
        ams2.Add("Automobilista 2", f);
    }
    var lmu = new GripChannels();
    for (int i = 0; i < GripChannels.CorneringFrames; i++)
    {
        var f = Frame(i % 2 == 0 ? 12f : -12f, 0.2f, null, null, null);
        f.SteeringShaftTorque = i % 2 == 0 ? 9f : -9f;
        lmu.Add("LMU", f);
    }
    var full = new GripChannels();
    for (int i = 0; i < 1500; i++)
    {
        int phase = i % 5;
        float lat = new[] { 0.3f, 9f, -11f, 0.5f, 13f }[phase];
        float steer = new[] { 0f, 0.2f, -0.25f, 0.01f, 0.3f }[phase];
        float k = 1f + (i % 7) * 0.05f;
        var f = Frame(lat, steer, new[] { 2.5f * k, -3.5f * k, 1.5f * k, -2f * k }, new[] { 4000f * k, 3500f * k, 4500f * k, 4200f * k },
            new[] { -3.5f * k, -3.25f * k, -2f * k, -1.75f * k });
        f.TyreAligningTorque = new[] { 12.5f * k, -11f * k, 0f, 0f };
        f.SteeringShaftTorque = phase == 2 ? -6.5f * k : 4.25f * k;
        f.TyreSlipSpeed = new[] { 0.125f * k, 0.25f * k, float.NaN, 0.5f };
        f.TyreGrip = new[] { 1.25f, 1.5f * k, 1f, 0.75f };
        f.TyreLateralStiffness = new[] { 100000f * k, 90000f, 0f, 85000.5f };
        full.Add("Le Mans Ultimate", f);
    }
    L(probe.Note ?? "no note"); L(ams2.Note ?? "no note"); L(lmu.Note ?? "no note"); L(full.Note ?? "no note");
}

H("heat colours");
{
    string Hex((byte R, byte G, byte B) c) => $"{c.R:x2}{c.G:x2}{c.B:x2}";
    var road = TyreWindow.FromMeasured(38.5f, 44.9f, 55.1f, 42.8f, 50.8f, 62.4f, 35f)!;
    var formula = TyreWindow.FromMeasured(86.9f, 98.2f, 110.6f, 89.4f, 100.4f, 112.7f)!;
    foreach (var (name, window) in new[] { ("slick", TyreWindow.Default), ("road", road), ("formula", formula) })
        L($"tyre {name}: " + string.Join(" ", Enumerable.Range(-1, 32).Select(i => Hex(HeatColors.Tyre(i * 5.0 + 0.5, window)))));
    var gameWindow = BrakeWindow.FromGame(false, new[] { 250f, 550f, 850f })!;
    foreach (var (name, window) in new[] { ("steel", BrakeWindow.Steel), ("carbon", BrakeWindow.CarbonCarbon), ("game", gameWindow) })
        foreach (var rear in new[] { false, true })
            L($"brake {name} rear {B(rear)}: " + string.Join(" ", Enumerable.Range(-1, 50).Select(i => Hex(HeatColors.Brake(i * 25.0 + 0.5, window, rear)))));
}

// ───────────────────────────────────────────── stint and advice ─────────────────────────────────────────────

StintData Stint(uint seed, int variant, int laps)
{
    var rng = new Lcg(seed);
    var d = new StintData();
    int frames = laps * 1200 + 300;
    for (int n = 0; n < frames; n++)
    {
        int phase = n % 1200;
        float noise = rng.Next();
        var s = new EngineerSample
        {
            Time = n * 0.05f, InCar = true, LapsCompleted = n / 1200, TrackLength = 4000f, LapDistance = phase * 4000f / 1200f,
            NumGears = 6, MaxRpm = 8000f, BrakeBias = 0.56f, WingFront = 3f, WingRear = 7f, Tc = variant == 0 ? 4 : -1, Abs = 2,
            TrackTemp = 28.5f, Rain = variant == 2 ? 0.4f + 0.2f * noise : 0f,
        };
        float k = 0.35f;
        if (phase < 400)
        {
            s.Speed = 55f + phase * 0.05f; s.Throttle = 1f; s.Gear = variant == 3 && phase > 100 ? 5 : 6;
            s.Rpm = variant == 1 ? 7950f : 6500f + phase; s.LateralAccel = 0.5f * noise; s.LongitudinalAccel = -1f;
        }
        else if (phase < 520)
        {
            s.Speed = 75f - (phase - 400) * 0.35f; s.Brake = 0.9f; s.Gear = 4; s.Rpm = 6000f;
            s.Steering = phase > 480 ? 0.12f : 0f; s.YawRate = phase > 480 ? 0.3f : 0f; s.LateralAccel = phase > 480 ? 6f : 0.3f;
            s.LongitudinalAccel = 14f + 4f * noise;
        }
        else if (phase < 760)
        {
            s.Speed = variant == 0 ? 42f : 33f; s.Throttle = 0.3f; s.Gear = 3; s.Rpm = 5500f; s.Steering = 0.25f; s.YawRate = 0.45f;
            s.LateralAccel = 13f + 3f * noise; s.LongitudinalAccel = 0.2f;
            if (variant == 1 && phase % 40 < 12) s.Steering = -0.2f;
        }
        else if (phase < 900)
        {
            s.Speed = 35f + (phase - 760) * 0.1f; s.Throttle = 0.8f; s.Gear = 3; s.Rpm = 6500f; s.Steering = 0.15f; s.YawRate = 0.3f;
            s.LateralAccel = 8.5f; s.LongitudinalAccel = -3f;
            if (variant == 1 && phase % 30 < 10) s.Steering = -0.1f;
        }
        else
        {
            s.Speed = 49f + (phase - 900) * 0.02f; s.Throttle = 0.5f; s.Gear = 5; s.Rpm = 6000f; s.LateralAccel = 0.2f; s.LongitudinalAccel = 0f;
        }
        for (int w = 0; w < 4; w++) s.TyreRps[w] = s.Speed * k;
        if (s.Brake > 0.3f && variant == 1 && phase % 6 < 2) s.TyreRps[0] = s.Speed * k * 0.5f;
        if (s.Brake > 0.3f && variant == 3 && phase % 5 < 2) s.TyreRps[3] = -s.Speed * k * 0.6f;
        if (phase >= 760 && phase < 900 && variant == 1 && phase % 4 == 0) s.TyreRps[2] = s.Speed * k * 1.3f;
        for (int w = 0; w < 4; w++)
        {
            bool front = w < 2;
            float b0 = variant switch { 2 => 58f, 3 => front ? 80f : 91f, 1 => front ? 96f : 84f, _ => 86f };
            float baseT = b0 + 2f * noise;
            float spread = variant switch { 2 => 0.25f, 1 => front ? 16f : 0.5f, 3 => 7f, _ => 6f };
            bool leftWheel = w is 0 or 2;
            float inner = baseT + spread / 2f, outer = baseT - spread / 2f;
            s.TyreTemp[w] = baseT;
            s.TyreTempCentre[w] = baseT + (variant == 1 && !front ? 7f : variant == 3 && front ? -6.5f : 0.5f);
            s.TyreTempLeft[w] = leftWheel ? outer : inner;
            s.TyreTempRight[w] = leftWheel ? inner : outer;
            float heat = s.Brake > 0.3f ? (phase - 400) * 3f : 0f;
            float brake0 = variant switch { 1 => front ? 560f : 520f, 2 => 120f, 3 => front ? 420f : 610f, _ => front ? 380f : 300f };
            s.BrakeTemp[w] = brake0 + heat;
            s.RideHeight[w] = front ? 4.5f : 6.5f;
        }
        if (variant == 1 && (phase % 150 < 9 || (phase >= 300 && phase < 330))) s.RideHeight[0] = 0.1f;
        if (variant == 1 && phase >= 300 && phase < 312) s.RideHeight[3] = 0.2f;
        if (variant == 3 && phase >= 640 && phase < 690) s.RideHeight[2] = 0.25f;
        s.WaterTemp = variant switch { 1 => 108f + 8f * noise, 2 => 66f + 5f * noise, _ => 92f };
        if (variant == 0)
        {
            s.TyreSlipAngle = new[] { 3f * noise, -3.5f * noise, 2f, -2.5f };
            s.TyreLoad = new[] { 4200f, 3800f + 900f * noise, 4600f, 4400f };
            s.TyreCamber = new[] { -3.25f, -3f, -1.75f, -1.5f - noise };
        }
        if (n / 1200 == 2 && phase < 60) s.Pit = PitPhase.InBox;
        if (n / 1200 == 2 && phase >= 60 && phase < 80) s.Speed = 5f;
        d.Add(s);
    }
    return d;
}

var stints = new (string, uint, int, int)[] { ("clean", 11, 0, 6), ("troubled", 23, 1, 6), ("wet", 5, 2, 4), ("rear", 31, 3, 5), ("short", 3, 1, 0) };

H("stint data");
foreach (var (name, seed, variant, laps) in stints)
{
    var d = Stint(seed, variant, laps);
    string Wheels(Func<int, float> f) => string.Join(" ", Enumerable.Range(0, 4).Select(w => R(f(w))));
    string Parts(Func<CornerPart, float> f) => string.Join(" ", Enum.GetValues<CornerPart>().Select(p => R(f(p))));
    string Spots(Axle axle) => string.Join(" ", d.LowSpotTimes(axle).Select(x => $"{R(x.Seconds)}@{R(x.Center)}"));
    L($"{name}: seconds {R(d.Seconds)} laps {d.Laps} max {R(d.MaxSpeed)} full {R(d.FullThrottleSeconds)} fraction {R(d.FullThrottleFraction)}");
    L($"  tyres {B(d.HasTyres)} flat {B(d.FlatTread)} avg {Wheels(d.TyreAvg)} | inner {Wheels(d.Inner)} | centre {Wheels(d.Centre)} | outer {Wheels(d.Outer)}");
    L($"  brakes {d.BrakeLaps} peaks {Wheels(d.BrakePeak)}");
    L($"  ride low {R(d.FrontLowSeconds)} {R(d.RearLowSeconds)} min {R(d.FrontMinRide)} {R(d.RearMinRide)} at speed {R(d.FrontRideAtSpeed)} {R(d.RearRideAtSpeed)} | front {Spots(Axle.Front)} | rear {Spots(Axle.Rear)}");
    L($"  engine water {R(d.WaterMax)} {R(d.WaterAvg)} limiter {R(d.LimiterTopGearSeconds)} top {d.TopGearUsed} of {d.NumGears} rpm {R(d.TopGearMaxRpmFraction)}");
    L($"  wheels {B(d.WheelSpeedsKnown)} braking {R(d.BrakingSeconds)} lock {R(d.FrontLockSeconds)} {R(d.RearLockSeconds)} power {R(d.PowerSeconds)} spin {R(d.WheelspinSeconds)}");
    L($"  corners {Parts(d.CornerSeconds)} | counter {Parts(p => d.CountersteerShare(p))} | fast {Parts(p => d.CountersteerShare(p, true))} | slow {Parts(p => d.CountersteerShare(p, false))} | fast share {R(d.FastCornerShare)}");
    L($"  rain {R(d.RainAvg)} bias {R(d.BrakeBias)} wings {R(d.WingFront)} {R(d.WingRear)} tc {d.Tc} abs {d.Abs} grip {string.Join(" ", Enum.GetValues<GripBand>().Select(b => $"{d.Grip.Laps(b)} {R(d.Grip.Value(b))}"))} | {d.Tyres.Describe()}");
}

H("setup advice");
{
    void Dump(string name, SetupAdvice a)
    {
        L($"{name}: wet {B(a.Wet)} laps {a.Laps} enough {B(a.Enough)} car '{a.CarDescription}' not adjustable [{string.Join(",", a.NotAdjustable)}] checks [{string.Join("; ", a.Checks.Select(c => $"{c.Area} {R(c.A)} {R(c.B)} {R(c.C)}"))}]");
        foreach (var c in a.Changes)
            L($"  {c.Param} {c.Axle} {c.Direction} because {c.Why} {R(c.Evidence)} severity {c.Severity} current {c.Current ?? "-"} verified {B(c.Verified)} spots [{string.Join(" ", c.Spots.Select(R))}]");
    }
    var cars = new[] { ("Automobilista 2", "GT3"), ("Automobilista 2", "F-Ultimate_Gen2"), ("Automobilista 2", "F-Vee"), ("Le Mans Ultimate", "Hypercar"), ("Assetto Corsa", "") };
    foreach (var (stintName, seed, variant, laps) in stints)
    {
        var d = Stint(seed, variant, laps);
        foreach (var (game, cls) in cars)
            foreach (var track in new[] { "Spa-Francorchamps", "Autodromo Nazionale Monza", "Circuit Zandvoort" })
            {
                var car = SetupCatalog.For(game, "car", cls);
                var advice = SetupAdvisor.Analyse(d, car, track, false);
                Dump($"{stintName} | {game} {cls} | {track} | need {SetupAdvisor.TrackNeed(track, d)}", advice);
            }
    }
    var troubled = Stint(23, 1, 6);
    var limited = SetupCatalog.For("Automobilista 2", "car", "F-Ultimate_Gen2");
    var tried = new[] { (SetupParam.BrakeBias, Axle.Both), (SetupParam.RideHeight, Axle.Front), (SetupParam.AntiRollBar, Axle.Rear) };
    Dump("tried", SetupAdvisor.Analyse(troubled, limited, "Spa", true, tried));
    limited.Limits[(SetupParam.Radiator, Axle.Both)] = SetupLimit.AtMax;
    limited.Limits[(SetupParam.BrakeBias, Axle.Both)] = SetupLimit.AtMax;
    limited.Limits[(SetupParam.Camber, Axle.Front)] = SetupLimit.Fixed;
    limited.Current[(SetupParam.TyrePressure, Axle.Both)] = "1.70 bar";
    limited.Current[(SetupParam.Packers, Axle.Front)] = "10mm";
    limited.Steps[(SetupParam.AntiRollBar, Axle.Rear)] = 0;
    SetupCapabilities.Apply(limited, SetupCapabilitySource.Game, new[]
    {
        new KeyValuePair<(SetupParam, Axle), SetupCapabilityState>((SetupParam.Packers, Axle.Front), SetupCapabilityState.Adjustable),
        new KeyValuePair<(SetupParam, Axle), SetupCapabilityState>((SetupParam.GearRatios, Axle.Both), SetupCapabilityState.Fixed),
    });
    Dump("limited", SetupAdvisor.Analyse(troubled, limited, "Spa", false));
    L($"limits changed {B(limited.LimitsChanged)} left {limited.Limits.Count}");
}

// ───────────────────────────────────────────── setup files ─────────────────────────────────────────────

H("setup file reader");
{
    void Dump(string name, CarSetupProfile p)
    {
        L($"{name}: {p.Game} | {p.Car} | {p.CarClass} | verified {B(p.Verified)} | {p.Source} | {p.SourceKey} [{string.Join(";", p.SourceArgs)}] | compounds {Names(p.Compounds)}");
        L($"  adjustable {Names(p.Adjustable)}");
        L($"  current {string.Join(" ", p.Current.Select(kv => $"{kv.Key.Item1}/{kv.Key.Item2}={kv.Value}"))}");
        L($"  steps {string.Join(" ", p.Steps.Select(kv => $"{kv.Key.Item1}/{kv.Key.Item2}={kv.Value}"))}");
        L($"  capabilities {string.Join(" ", p.Capabilities.Select(kv => $"{kv.Key.Item1}/{kv.Key.Item2}={kv.Value.State}/{kv.Value.Source}"))}");
    }
    Dump("lmu", SetupFileReader.ParseSvm(File.ReadAllLines(Path.Combine(setupData, "lmu_gt3.svm")), "Porsche 911 GT3 R", "GT3"));
    Dump("ac", SetupFileReader.ParseAcIni(File.ReadAllLines(Path.Combine(setupData, "ac_gt3.ini")), "ks_porsche_911_gt3_r_2016"));
}

H("setup files");
{
    byte[] Latin(string s) => Encoding.Latin1.GetBytes(s);
    var ac = "[CAMBER_LF]\r\nVALUE=-27\r\n\r\n[ARB_FRONT]\r\nVALUE=45000\r\n\r\n[CAR]\r\nMODEL=mclaren_720s_gt3_evo\r\n\r\n[WING_1]\r\nVALUE=3\r\n";
    var acc = "{\n\t\"carName\": \"bmw_m4_gt3\",\n\t\"basicSetup\":\n\t{\n\t\t\"tyres\":\n\t\t{\n\t\t\t\"tyreCompound\": 0,\n\t\t\t\"tyrePressure\": [ 73, 74, 68, 68 ]\n\t\t},\n\t\t\"alignment\": { \"staticCamber\": [ -3.5722627639770508, -3.5 ] }\n\t},\n\t\"advancedSetup\": { \"aeroBalance\": { \"brakeDuct\": [ 3, 2 ] }, \"pitStrategy\": [ { \"tyres\": { \"tyrePressure\": [ 50, 50, 52, 52 ] } } ] }\n}";
    var lmu = "VehicleClassSetting=\"992S_PC\"\r\n//VEH=C:\\X.VEH\r\n//Note: settings commented out if using the default\r\n[SUSPENSION]\r\n//FrontAntiSwaySetting=6//60 N/mm\r\nRearAntiSwaySetting=2//20 N/mm\r\n[FRONTLEFT]\r\nCamberSetting=30//-2.5 deg\r\n[GENERAL]\r\nNotes=\"\"\r\n";
    var rbr = "((\"CarSetup\"\n  Car\n  (\"Car\"\n   MaxSteeringLock\t\t1.25\n   FrontRollBarStiffness\t6000\n   )\n  Drive\n  (\":-D\"\n   CenterSpeedMapVelocity_00\t0.00\t\tCenterSpeedMapFactor_00\t0.0\n   GearId0\t1\n   )\n  SpringDamperLF\n  (\":-D\"\n   SpringStiffness\t45000\n   )\n))\n";
    var beam = "{\n  \"format\":2,\n  \"model\":\"pickup\",\n  \"parts\":{\"pickup_ABS\":\"\"},\n  \"vars\":{\"$camber_F\":-0.5,\"$tirepressure_F\":30}\n}";
    var ace = Convert.FromHexString("0a2c0a0800d00447008009461" + "59a9969411a0a0d00008c42150000c842220f0d3333b33e15cdcc0c3f1d00002042");
    var samples = new (string, byte[], SetupFormat, (string, string)[])[]
    {
        ("ac", Latin(ac), SetupFormat.AcIni, new[] { ("WING_1", "5"), ("CAR/MODEL", "other_car"), ("ARB_FRONT", "4.6e4") }),
        ("ac gt3", File.ReadAllBytes(Path.Combine(setupData, "ac_gt3.ini")), SetupFormat.AcIni, new[] { ("PRESSURE_LF", "27"), ("FUEL", "42") }),
        ("acc", Encoding.UTF8.GetBytes(acc), SetupFormat.AccJson, new[] { ("basicSetup.alignment.staticCamber[1]", "-3.25"), ("basicSetup.tyres.tyreCompound", "1"), ("carName", "café <racer> & 'co'\t\\") }),
        ("lmu", Latin(lmu), SetupFormat.LmuSvm, new[] { ("GENERAL/Notes", "\"dry\""), ("FRONTLEFT/CamberSetting", "31"), ("SUSPENSION/FrontAntiSwaySetting", "6") }),
        ("lmu gt3", File.ReadAllBytes(Path.Combine(setupData, "lmu_gt3.svm")), SetupFormat.LmuSvm, new[] { ("REARLEFT/PressureSetting", "4"), ("CONTROLS/RearBrakeSetting", "12"), ("GENERAL/FuelSetting", "60") }),
        ("rbr", Latin(rbr), SetupFormat.RbrLsp, new[] { ("Drive/CenterSpeedMapVelocity_00", "12.50"), ("Drive/GearId0", "2") }),
        ("beamng", Encoding.UTF8.GetBytes(beam), SetupFormat.BeamNgPc, new[] { ("vars.$camber_F", "-1.25"), ("parts.pickup_ABS", "pickup_ABS_race") }),
        ("ace", ace, SetupFormat.AcEvoProto, new[] { ("1.1[1]", "9000.5"), ("1.4.3", "38") }),
    };
    foreach (var (name, data, format, changes) in samples)
    {
        var f = SetupFiles.Parse(data, format);
        L($"{name}: {f.Game} | car '{f.Car}' | {f.Values.Count} values");
        foreach (var v in f.Values)
            L($"  {v} | {v.Kind} {(v.Number is double n ? RD(n) : "-")}{(v.Param is { } p ? $" -> {p} {v.Axle}" : "")}");
        foreach (var (key, raw) in changes) f.Set(key, raw);
        L($"  changed: {Convert.ToHexString(f.ToBytes()).ToLowerInvariant()}");
    }
    var g = SetupFiles.Parse(Encoding.UTF8.GetBytes(beam), SetupFormat.BeamNgPc);
    g.Set("vars.$camber_F", -0.1 - 0.2);
    g.Set("vars.$tirepressure_F", 1e17);
    L($"  numbers: {g.Get("vars.$camber_F")} {g.Get("vars.$tirepressure_F")}");
}

// ───────────────────────────────────────────── setup screens ─────────────────────────────────────────────

var fixtures = Path.Combine(repo, "tools", "setup-screen-test", "fixtures");
ScreenText Screen(string name) => JsonSerializer.Deserialize<ScreenText>(File.ReadAllText(Path.Combine(fixtures, name + ".json")))!;

H("screen readings");
foreach (var name in new[] { "ams2-fultimate-drivetrain", "ams2-fultimate-suspension", "ams2-garage-menu", "ams2-ginetta-drivetrain",
    "ams2-ginetta-quick", "ams2-ginetta-suspension", "ams2-ginetta-tyres", "ams2-ligier-suspension", "ams2-session-settings",
    "r3e-bmw-driveline", "r3e-bmw-electronics", "r3e-bmw-front", "r3e-bmw-rear", "r3e-ktm-general" })
{
    var text = Screen(name);
    foreach (var style in Enum.GetValues<SetupScreenStyle>())
    {
        var r = SetupScreenReader.Read(text, style);
        L($"{name} {style}: setup screen {B(r.IsSetupScreen)} adjustable {r.Adjustable}");
        foreach (var i in r.Items) L($"  {i.Param}/{i.Axle} = {i.Value} fixed {B(i.Fixed)} [{i.Label}]");
    }
}
foreach (var line in Screen("r3e-ktm-general").ToString().Split('\n').Take(12)) L(line);

H("screen memory file");
{
    var path = Path.Combine(temp, "carlo_setup_screens.json");
    var mem = new SetupScreenMemory(path);
    var tab1 = new SetupScreenReading(new[]
    {
        new SetupScreenItem(SetupParam.Springs, Axle.Front, "spring rate", "120 N/mm", false),
        new SetupScreenItem(SetupParam.AntiRollBar, Axle.Front, "anti roll bar", "5", false),
        new SetupScreenItem(SetupParam.AntiRollBar, Axle.Rear, "anti roll bar", "Fixed", true),
        new SetupScreenItem(SetupParam.Camber, Axle.Front, "camber", "-3.2", false),
    });
    var tab2 = new SetupScreenReading(new[]
    {
        new SetupScreenItem(SetupParam.BrakeBias, Axle.Both, "brake bias", "56.0 %", false),
        new SetupScreenItem(SetupParam.TractionControl, Axle.Both, "traction control", "N/A", true),
        new SetupScreenItem(SetupParam.RearWing, Axle.Rear, "rear wing", "4", false),
        new SetupScreenItem(SetupParam.TyrePressure, Axle.Front, "tyre pressure", "27.5 psi", false),
    });
    var now = new DateTime(2026, 11, 22, 14, 3, 12, DateTimeKind.Utc);
    mem.Merge("Automobilista 2", "Formula Vee", tab1, now);
    mem.Merge("Automobilista 2", "Formula Vee", tab2, new DateTime(2026, 11, 22, 15, 0, 0));
    mem.Merge("Automobilista 2", "Formula Vee", tab2, now);
    foreach (var line in File.ReadAllLines(path)) L(line);
}

File.WriteAllText(Path.Combine(setupData, "golden.txt"), o.ToString());
Directory.Delete(temp, true);
Console.WriteLine("golden files written");

sealed class Lcg(uint seed)
{
    private uint _state = seed;
    public float Next()
    {
        _state = unchecked(_state * 1103515245u + 12345u);
        return ((_state >> 16) & 0x7fff) / 32768f;
    }
}
