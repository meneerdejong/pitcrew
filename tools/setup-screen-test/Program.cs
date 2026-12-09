// setup-screen-test: reading AMS2's and RaceRoom's setup screen (PitCrew.Core/Setup/Screen, PitCrew.Services/Ocr).
//
//   setup-screen-test                  self-test: screens drawn here, read by Windows' OCR, checked
//   setup-screen-test read <image>...  what PitCrew reads off a real screenshot (the app keeps the first ones in
//                                      %LOCALAPPDATA%\PitCrew\SetupScreens)
//
// The drawn screens are guesses at the games' layouts (no picture of either setup screen existed on 22 November 2026);
// the real pictures decide.
using System.Drawing;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.Setup.Screen;
using PitCrewSharp.Services.Ocr;

#pragma warning disable CA1416  // Windows only, like the OCR it tests

if (args.Length > 1 && args[0] == "read")
{
    foreach (var file in args[1..])
    {
        using var bmp = new Bitmap(file);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var text = SetupScreenWatcher.Read(bmp);
        var reading = SetupScreenReader.Read(text);
        Console.WriteLine($"== {file} ({bmp.Width}x{bmp.Height}, {sw.ElapsedMilliseconds} ms) setup screen: {reading.IsSetupScreen}");
        foreach (var i in reading.Items) Console.WriteLine($"   {i.Param}/{i.Axle} = {i.Value}{(i.Fixed ? " (fixed)" : "")}   [{i.Label}]");
        Console.WriteLine("-- OCR --\n" + text);
    }
    return 0;
}

// fixture <image> <out.json>: what the OCR read off a real screenshot, saved as text for the tests below (the pictures
// themselves stay out of git).
if (args.Length == 3 && args[0] == "fixture")
{
    using var bmp = new Bitmap(args[1]);
    var read = SetupScreenWatcher.Read(bmp);
    File.WriteAllText(args[2], System.Text.Json.JsonSerializer.Serialize(read, new System.Text.Json.JsonSerializerOptions { WriteIndented = false }));
    Console.WriteLine($"{args[2]}: {read.Lines.Count} lines");
    return 0;
}

// learn <folder> <memory.json>: read the kept pictures again (the app keeps them as yyyyMMdd-HHmmss-AMS2|R3E-<car>.jpg)
// and put what they show in the memory Carlo uses, as if the setup screen had been open now.
if (args.Length == 3 && args[0] == "learn")
{
    var mem = new SetupScreenMemory(args[2]);
    var pictures = Directory.GetFiles(args[1], "*.jpg", SearchOption.AllDirectories).OrderBy(Path.GetFileName).ToList();
    var lastFull = new Dictionary<string, DateTime>();
    foreach (var file in pictures)
    {
        var parts = Path.GetFileNameWithoutExtension(file).Split('-', 4);
        if (parts.Length < 4) continue;
        var game = parts[2] == "AMS2" ? "Automobilista 2" : "RaceRoom Racing Experience";
        using var bmp = new Bitmap(file);
        var reading = SetupScreenReader.Read(SetupScreenWatcher.Read(bmp), SetupScreenWatcher.StyleOf(game));
        // As the app does: a short tab (RaceRoom's ELECTRONICS, DRIVELINE) counts within two minutes of a full one.
        var when = File.GetLastWriteTime(file);
        bool shortTab = reading.Adjustable >= 2 && lastFull.TryGetValue(parts[3], out var full) && when - full < TimeSpan.FromMinutes(2);
        if (reading.IsSetupScreen) lastFull[parts[3]] = when;
        else if (!shortTab) continue;
        mem.Merge(game, parts[3], reading, File.GetLastWriteTime(file));
    }
    foreach (var car in pictures.Select(f => Path.GetFileNameWithoutExtension(f).Split('-', 4)).Where(p => p.Length == 4).Select(p => (p[2], p[3])).Distinct())
    {
        var game = car.Item1 == "AMS2" ? "Automobilista 2" : "RaceRoom Racing Experience";
        if (!mem.Apply(SetupCatalog.For(game, car.Item2, ""), game, car.Item2, out var profile)) continue;
        var entry = mem.For(game, car.Item2)!;
        Console.WriteLine($"{car.Item2}: adjustable {string.Join(", ", profile.Adjustable.OrderBy(p => p))}");
        Console.WriteLine($"   not adjustable: {string.Join(", ", entry.Settings.Where(s => s.Value.Fixed).Select(s => s.Key))}");
    }
    return 0;
}

if (args.Length >= 2 && args[0] == "show-fixture")
{
    foreach (var f in args[1..])
    {
        var r = SetupScreenReader.Read(System.Text.Json.JsonSerializer.Deserialize<ScreenText>(File.ReadAllText(f))!);
        Console.WriteLine($"== {Path.GetFileName(f)}: setup screen {r.IsSetupScreen} ({r.Adjustable} adjustable)");
        foreach (var i in r.Items.OrderBy(i => i.Param).ThenBy(i => i.Axle))
            Console.WriteLine($"   {i.Param}/{i.Axle} = {i.Value}{(i.Fixed ? " (not adjustable)" : "")}   [{i.Label}]");
    }
    return 0;
}

int failures = 0;
void Check(bool ok, string what) { if (!ok) { failures++; Console.WriteLine("FAIL " + what); } }

// Draws rows of (x, text) at a y, light text on the dark navy of a game menu, at 1920x1080.
ScreenText Draw(string name, params (float X, float Y, string Text, bool Grey)[] items)
{
    using var bmp = new Bitmap(1920, 1080);
    using (var g = Graphics.FromImage(bmp))
    {
        g.Clear(Color.FromArgb(18, 22, 38));
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using var f = new Font("Segoe UI", 15);
        using var grey = new SolidBrush(Color.FromArgb(120, 120, 130));
        foreach (var (x, y, t, isGrey) in items) g.DrawString(t, f, isGrey ? grey : Brushes.White, x, y);
    }
    var text = SetupScreenWatcher.Read(bmp);
    if (args.Contains("--show")) Console.WriteLine($"-- {name} --\n{text}");
    return text;
}

// 1. A list with the axle in the label and a Front heading (the kind AMS2's tabs look like, as far as known).
{
    var text = Draw("list",
        (80, 60, "SUSPENSION", false),
        (80, 140, "Front Spring Rate", false), (700, 140, "120 N/mm", false),
        (80, 190, "Rear Spring Rate", false), (700, 190, "95 N/mm", false),
        (80, 240, "Front Anti-Roll Bar", false), (700, 240, "5", false),
        (80, 290, "Rear Anti-Roll Bar", false), (700, 290, "Fixed", true),
        (80, 380, "FRONT", false),
        (80, 430, "Camber", false), (700, 430, "-3.2°", false),
        (80, 480, "Toe In", false), (700, 480, "0.10°", false),
        (80, 560, "Brake Bias", false), (700, 560, "56.0 %", false),
        (80, 610, "Traction Control", false), (700, 610, "N/A", true));
    var r = SetupScreenReader.Read(text);
    Check(r.IsSetupScreen, "list: is the setup screen");
    Check(r.Items.Any(i => i is { Param: SetupParam.Springs, Axle: Axle.Front } && i.Value.Contains("120")), "list: front spring 120");
    Check(r.Items.Any(i => i is { Param: SetupParam.Springs, Axle: Axle.Rear }), "list: rear spring");
    Check(r.Items.Any(i => i is { Param: SetupParam.AntiRollBar, Axle: Axle.Front, Value: "5", Fixed: false }), "list: front bar 5");
    Check(r.Items.Any(i => i is { Param: SetupParam.AntiRollBar, Axle: Axle.Rear, Fixed: true }), "list: rear bar fixed");
    Check(r.Items.Any(i => i is { Param: SetupParam.Camber, Axle: Axle.Front }), "list: camber under FRONT heading");
    Check(r.Items.Any(i => i is { Param: SetupParam.BrakeBias } && i.Value.Contains("56")), "list: brake bias");
    Check(r.Items.Any(i => i is { Param: SetupParam.TractionControl, Fixed: true }), "list: TC N/A is fixed");
}

// 2. Front and Rear columns (the kind RaceRoom's garage looks like, as far as known).
{
    var text = Draw("columns",
        (600, 100, "Front", false), (1000, 100, "Rear", false),
        (80, 160, "Tyre Pressure", false), (600, 160, "27.5 psi", false), (1000, 160, "26.0 psi", false),
        (80, 210, "Ride Height", false), (600, 210, "55 mm", false), (1000, 210, "70 mm", false),
        (80, 260, "Slow Bump", false), (600, 260, "6", false), (1000, 260, "4", false),
        (80, 310, "Slow Rebound", false), (600, 310, "8", false), (1000, 310, "7", false),
        (80, 360, "Wing", false), (1000, 360, "4", false));
    var r = SetupScreenReader.Read(text);
    Check(r.IsSetupScreen, "columns: is the setup screen");
    Check(r.Items.Any(i => i is { Param: SetupParam.TyrePressure, Axle: Axle.Front } && i.Value.Contains("27.5")), "columns: front pressure");
    Check(r.Items.Any(i => i is { Param: SetupParam.TyrePressure, Axle: Axle.Rear } && i.Value.Contains("26")), "columns: rear pressure");
    Check(r.Items.Count(i => i.Param == SetupParam.RideHeight) == 2, "columns: ride height both axles");
    Check(r.Items.Any(i => i is { Param: SetupParam.SlowRebound, Axle: Axle.Rear, Value: "7" }), "columns: rear rebound 7");
}

// 3. A menu that mentions ABS and TC is not the setup screen.
{
    var text = Draw("menu",
        (80, 100, "DRIVING AIDS", false),
        (80, 160, "ABS", false), (600, 160, "On", false),
        (80, 210, "Traction Control", false), (600, 210, "Off", false),
        (80, 260, "Field of View", false), (600, 260, "62", false),
        (80, 310, "Volume", false), (600, 310, "80", false));
    Check(!SetupScreenReader.Read(text).IsSetupScreen, "menu: driving aids are not the setup screen");
}

// 4. Memory: two tabs make one car; Carlo's profile gets what the screen showed.
{
    var path = Path.Combine(Path.GetTempPath(), $"pitcrew-setup-screens-{Guid.NewGuid():N}.json");
    try
    {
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
        Check(mem.Merge("Automobilista 2", "Formula Vee", tab1, DateTime.Now), "memory: first tab is new");
        Check(mem.Merge("Automobilista 2", "Formula Vee", tab2, DateTime.Now), "memory: second tab adds");
        Check(!mem.Merge("Automobilista 2", "Formula Vee", tab2, DateTime.Now), "memory: the same tab again teaches nothing");
        var again = new SetupScreenMemory(path);  // read back from the file
        var classGuess = SetupCatalog.For("Automobilista 2", "Formula Vee", "F-Vee");
        Check(again.Apply(classGuess, "Automobilista 2", "Formula Vee", out var p), "memory: applies");
        Check(p.Has(SetupParam.Springs) && p.Has(SetupParam.RearWing) && p.Has(SetupParam.AntiRollBar), "profile: what the screen showed is adjustable");
        Check(!p.Has(SetupParam.TractionControl), "profile: TC shown N/A is not");
        Check(p.Blocked(SetupParam.AntiRollBar, Axle.Rear, Adjust.Up) && !p.Blocked(SetupParam.AntiRollBar, Axle.Front, Adjust.Up), "profile: rear bar fixed, front free");
        Check(p.CurrentValue(SetupParam.BrakeBias, Axle.Both) == "56.0 %", "profile: current value from the screen");
        Check(p.SourceKey == "ui.carlo.src.setup_screen" && p.SourceArgs.SequenceEqual(new[] { "AMS2" }), "profile: source is the AMS2 setup screen");
        Check(!p.Verified, "profile: eight settings seen, not yet the car's own list");
        Check(!again.Apply(classGuess, "Automobilista 2", "Other car", out _), "memory: another car knows nothing");
    }
    finally { File.Delete(path); }
}

// 5. RaceRoom's classes: every class in the game's own list gets a family, not the general list.
{
    Check(SetupCatalog.For("RaceRoom Racing Experience", "BMW M4 GT3", "GTR 3").SourceArgs.SequenceEqual(new[] { "RaceRoom", "GTR 3" }), "RaceRoom: GTR 3 is a class");
    Check(SetupCatalog.For("RaceRoom Racing Experience", "x", "FR X-22 Cup").Has(SetupParam.FrontWing), "RaceRoom: FR X-22 has a front wing");
    Check(!SetupCatalog.For("RaceRoom Racing Experience", "x", "Porsche 992 GT3 Cup").Has(SetupParam.DiffPower), "RaceRoom: a cup car has no diff");
    var data = @"C:\Program Files (x86)\Steam\steamapps\common\raceroom racing experience\Game\GameData\General\r3e-data.json";
    if (File.Exists(data))
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(data));
        var unknown = doc.RootElement.GetProperty("classes").EnumerateObject()
            .Select(c => c.Value.GetProperty("Name").GetString() ?? "")
            .Where(n => SetupCatalog.For("RaceRoom Racing Experience", "x", n).SourceKey != "ui.carlo.src.game_class").ToList();
        Check(unknown.Count == 0, "RaceRoom: classes without a family: " + string.Join(", ", unknown));
    }
}

// 6. AMS2's real setup screens, as the owner opened them on 22 November 2026 (what the OCR read, names removed; checked
//    against the screenshots by eye).
{
    var dir = Path.Combine(AppContext.BaseDirectory, "fixtures");
    if (!Directory.Exists(dir)) dir = Path.Combine(Directory.GetCurrentDirectory(), "tools", "setup-screen-test", "fixtures");
    SetupScreenReading R(string name) =>
        SetupScreenReader.Read(System.Text.Json.JsonSerializer.Deserialize<ScreenText>(File.ReadAllText(Path.Combine(dir, name + ".json")))!);
    SetupScreenItem? I(SetupScreenReading r, SetupParam p, Axle a) => r.Items.FirstOrDefault(i => i.Param == p && i.Axle == a);

    var susp = R("ams2-ginetta-suspension");
    Check(susp.IsSetupScreen, "AMS2 Ginetta suspension: the setup screen");
    Check(I(susp, SetupParam.Caster, Axle.Front) is { Fixed: true }, "AMS2 Ginetta: caster greyed, not adjustable");
    Check(I(susp, SetupParam.Camber, Axle.Front) is { Value: "-2.6 deg", Fixed: false }, "AMS2 Ginetta: camber front -2.6 deg");
    Check(I(susp, SetupParam.Packers, Axle.Front) is { Value: "10mm" }, "AMS2 Ginetta: bump stop at the wheel 10mm, not the third spring's 5mm");
    Check(I(susp, SetupParam.SlowRebound, Axle.Rear) is { Value: "30" }, "AMS2 Ginetta: slow rebound rear 30");
    Check(I(susp, SetupParam.RideHeight, Axle.Rear) is { Value: "63mm" }, "AMS2 Ginetta: ride height rear 63mm");
    Check(I(susp, SetupParam.AntiRollBar, Axle.Front) is { Value: "11" } && I(susp, SetupParam.Toe, Axle.Rear) is { Fixed: false }, "AMS2 Ginetta: bar and toe from the centre panels");

    var drive = R("ams2-ginetta-drivetrain");
    Check(I(drive, SetupParam.Radiator, Axle.Both) is { Fixed: false }, "AMS2 Ginetta: radiator white, adjustable (its 80% not read by the OCR)");
    Check(I(drive, SetupParam.DiffPreload, Axle.Both) is { Value: "60Nm" }, "AMS2 Ginetta: preload 60Nm");
    Check(I(drive, SetupParam.TractionControl, Axle.Both) is { Value: "8" } && I(drive, SetupParam.FinalDrive, Axle.Both) is { Value: "2.818" }, "AMS2 Ginetta: TC 8, final drive 2.818");

    var tyres = R("ams2-ginetta-tyres");
    Check(I(tyres, SetupParam.TyrePressure, Axle.Front) is { Value: "1.70 bar" } && I(tyres, SetupParam.TyrePressure, Axle.Rear) is { Value: "1.68 bar" }, "AMS2 Ginetta: pressures");
    Check(I(tyres, SetupParam.BrakePressure, Axle.Both) is { Fixed: false }, "AMS2 Ginetta: brake pressure adjustable");
    Check(I(tyres, SetupParam.BrakeDucts, Axle.Front) is { Fixed: false } && I(tyres, SetupParam.BrakeDucts, Axle.Rear) is { Fixed: false } rear
          && !rear.Value.Contains("bar"), "AMS2 Ginetta: both ducts adjustable, the rear one not given the tyre gauge's text");
    Check(I(tyres, SetupParam.FrontWing, Axle.Front) is { Value: "2.00" }, "AMS2 Ginetta: front downforce 2.00");

    var quick = R("ams2-ginetta-quick");
    Check(quick.IsSetupScreen && I(quick, SetupParam.BrakeBias, Axle.Both) is { Value: "55.0 / 45.0" }, "AMS2 quick setup: brake bias 55.0 / 45.0");
    Check(I(quick, SetupParam.AntiRollBar, Axle.Rear) is { Value: "11" }, "AMS2 quick setup: rear bar 11");

    Check(I(R("ams2-fultimate-drivetrain"), SetupParam.TractionControl, Axle.Both) is { Fixed: true }, "AMS2 Formula Ultimate: no TC (greyed)");
    Check(I(R("ams2-ligier-suspension"), SetupParam.Caster, Axle.Front) is { Value: "7.0 deg", Fixed: false }, "AMS2 Ligier: caster 7.0 deg");
    Check(!R("ams2-session-settings").IsSetupScreen && !R("ams2-garage-menu").IsSetupScreen, "AMS2: session settings and garage menu are not the setup screen");

    // RaceRoom, the same day (BMW M4 GT3 DTM; the KTM's GENERAL tab): arrows on both sides = adjustable.
    var r3eFront = R("r3e-bmw-front");
    Check(r3eFront.IsSetupScreen && I(r3eFront, SetupParam.Springs, Axle.Front) is { Value: "280.0 N/mm", Fixed: false }, "RaceRoom BMW: front spring 280.0 N/mm");
    Check(I(r3eFront, SetupParam.AntiRollBar, Axle.Front) is { Fixed: false }, "RaceRoom BMW: the SHARED anti-roll bar on the FRONT tab is the front's");
    Check(I(r3eFront, SetupParam.FrontWing, Axle.Front) is { Value: "1", Fixed: true }, "RaceRoom BMW: DOWNFORCE 1 without arrows is fixed");
    Check(!r3eFront.Items.Any(i => i.Param == SetupParam.BrakeBias), "RaceRoom: the help panel's BRAKE BIAS heading is not a setting");
    var r3eRear = R("r3e-bmw-rear");
    Check(I(r3eRear, SetupParam.RearWing, Axle.Rear) is { Value: "7 deg", Fixed: false } && I(r3eRear, SetupParam.AntiRollBar, Axle.Rear) is { Fixed: false },
          "RaceRoom BMW: rear wing 7 deg and rear bar adjustable");
    var r3eDrive = R("r3e-bmw-driveline");
    Check(I(r3eDrive, SetupParam.GearRatios, Axle.Both) is { Fixed: true }, "RaceRoom BMW: gear ratios without arrows are fixed");
    Check(I(r3eDrive, SetupParam.EngineMap, Axle.Both) is { Fixed: false } && I(r3eDrive, SetupParam.DiffPreload, Axle.Both) is { Fixed: false },
          "RaceRoom BMW: engine map and preload adjustable");
    var r3eGeneral = R("r3e-ktm-general");
    Check(I(r3eGeneral, SetupParam.BrakePressure, Axle.Both) is { Fixed: false }, "RaceRoom KTM: brake pressure adjustable though its value was not read");
    Check(I(R("r3e-bmw-electronics"), SetupParam.TractionControl, Axle.Both) is { Fixed: false }, "RaceRoom BMW: TC adjustable");

    // The four Ginetta tabs make one car for Carlo.
    var path = Path.Combine(Path.GetTempPath(), $"pitcrew-setup-screens-{Guid.NewGuid():N}.json");
    try
    {
        var mem = new SetupScreenMemory(path);
        foreach (var r in new[] { quick, tyres, susp, drive }) mem.Merge("Automobilista 2", "Ginetta G58 Gen2", r, DateTime.Now);
        mem.Apply(SetupCatalog.For("Automobilista 2", "Ginetta G58 Gen2", "P3"), "Automobilista 2", "Ginetta G58 Gen2", out var car);
        Check(car.Verified && !car.Has(SetupParam.Caster) && car.Has(SetupParam.Radiator) && car.Has(SetupParam.BrakeDucts)
              && car.Has(SetupParam.DiffPreload) && car.Has(SetupParam.FastRebound), "AMS2 Ginetta: Carlo's list from the four tabs");
        Check(car.CurrentValue(SetupParam.TyrePressure, Axle.Front) == "1.70 bar", "AMS2 Ginetta: Carlo knows the front pressure");
    }
    finally { File.Delete(path); }
}

SetupCapabilityChecks.Run(Check);

// 7. The garage observations written into SetupCapabilitySeed (Codex, 22 November) and what the reader takes off the same
//    screens must not disagree: per setting and axle, adjustable or fixed, wherever both say something.
{
    var dir = Path.Combine(AppContext.BaseDirectory, "fixtures");
    void Agree(SetupCapabilityCar car, SetupScreenStyle style, params string[] fixtures)
    {
        var seed = new CarSetupProfile { Game = car.Game, Car = car.Car, CarClass = car.CarClass };
        SetupCapabilities.Apply(seed, SetupCapabilitySource.Research, SetupCapabilitySeed.For(car));
        var screen = new CarSetupProfile { Game = car.Game, Car = car.Car, CarClass = car.CarClass };
        foreach (var f in fixtures)
            SetupCapabilities.Apply(screen, SetupCapabilitySource.Game, SetupScreenReader.Read(
                System.Text.Json.JsonSerializer.Deserialize<ScreenText>(File.ReadAllText(Path.Combine(dir, f + ".json")))!, style).Items
                .GroupBy(i => (i.Param, i.Axle)).Select(g => new KeyValuePair<(SetupParam, Axle), SetupCapabilityState>(g.Key,
                    g.Any(i => !i.Fixed) ? SetupCapabilityState.Adjustable : SetupCapabilityState.Fixed)));
        var clashes = screen.Capabilities
            .Where(kv => seed.Capabilities.TryGetValue(kv.Key, out var s) && s.State != SetupCapabilityState.Unknown && s.State != kv.Value.State)
            .Select(kv => $"{kv.Key.Item1}/{kv.Key.Item2}: screen {kv.Value.State}, seed {seed.Capabilities[kv.Key].State}").ToList();
        int overlap = screen.Capabilities.Keys.Count(seed.Capabilities.ContainsKey);
        Check(clashes.Count == 0 && overlap >= 5, $"{car.Car}: screen and seed agree on {overlap} settings" + (clashes.Count > 0 ? ": " + string.Join("; ", clashes) : ""));
    }
    Agree(SetupCapabilityCar.From("Automobilista 2", "Ginetta G58 Gen2", "P1Gen2")!.Value, SetupScreenStyle.Panels,
          "ams2-ginetta-quick", "ams2-ginetta-tyres", "ams2-ginetta-suspension", "ams2-ginetta-drivetrain");
    Agree(SetupCapabilityCar.From("Automobilista 2", "Formula Ultimate Hybrid Gen3", "F-Ultimate_Gen2")!.Value, SetupScreenStyle.Panels,
          "ams2-fultimate-suspension", "ams2-fultimate-drivetrain");
    Agree(SetupCapabilityCar.From("RaceRoom Racing Experience", "BMW M4 GT3 DTM", "DTM 2024")!.Value, SetupScreenStyle.Arrows,
          "r3e-bmw-front", "r3e-bmw-rear", "r3e-bmw-electronics", "r3e-bmw-driveline");

    // A change on both axles is still advised when one axle can make it ("pressures down all round", rear fixed).
    var car = new CarSetupProfile { Game = "RaceRoom", Car = "x", CarClass = "y" };
    SetupCapabilities.Apply(car, SetupCapabilitySource.Game, new Dictionary<(SetupParam, Axle), SetupCapabilityState>
    {
        [(SetupParam.TyrePressure, Axle.Front)] = SetupCapabilityState.Adjustable,
        [(SetupParam.TyrePressure, Axle.Rear)] = SetupCapabilityState.Fixed,
    });
    Check(!car.Blocked(SetupParam.TyrePressure, Axle.Both, Adjust.Down) && car.Blocked(SetupParam.TyrePressure, Axle.Rear, Adjust.Down),
          "both axles: blocked only when both are fixed; the fixed axle on its own is");
}

// 8. The setup options on Carlo's tab (SetupOptions): ticks and sliders, saved per car, last word over the game's screen.
{
    var path = Path.Combine(Path.GetTempPath(), $"pitcrew-setup-options-{Guid.NewGuid():N}.json");
    try
    {
        var ams2 = SetupOptions.For("Automobilista 2");
        Check(ams2.Any(r => r is { Param: SetupParam.Packers, Axle: Axle.Front, LabelKey: "ui.setup.param.bump_stop" }),
              "AMS2 calls packers bump stops, per axle");
        Check(SetupOptions.For("Le Mans Ultimate").Any(r => r is { Param: SetupParam.Packers, LabelKey: "ui.setup.param.packers" }),
              "LMU keeps packers");
        Check(!SetupOptions.For("RaceRoom Racing Experience").Any(r => r.Param == SetupParam.Packers),
              "RaceRoom has no packers line");

        CarSetupProfile Profile()
        {
            var p = SetupCatalog.For("Automobilista 2", "Ginetta G58 Gen2", "P1Gen2");
            // the game's screen says the rear bar can be adjusted
            SetupCapabilities.Apply(p, SetupCapabilitySource.Game, new Dictionary<(SetupParam, Axle), SetupCapabilityState>
            { [(SetupParam.AntiRollBar, Axle.Rear)] = SetupCapabilityState.Adjustable });
            SetupOverrides.Apply(p, path);
            SetupOverrides.ApplyOptions(p, path);
            return p;
        }
        var row = ams2.First(r => r is { Param: SetupParam.AntiRollBar, Axle: Axle.Rear });
        Check(SetupOptions.Read(Profile(), "Automobilista 2", path).First(s => s.Row == row) is { Available: true, Low: "", High: "" },
              "a fresh car: ticked, no range yet");

        SetupOverrides.SetOption(path, "Ginetta G58 Gen2", row.Param, row.Axle, available: false, low: "", high: "");
        var p1 = Profile();
        Check(!SetupOptions.Available(p1, row) && p1.Blocked(SetupParam.AntiRollBar, Axle.Rear, Adjust.Down)
              && !p1.Blocked(SetupParam.AntiRollBar, Axle.Front, Adjust.Down),
              "untick: Carlo leaves the rear bar alone though the game's screen showed it, the front one stays free");

        // the game's screen says the rear bar is on 1, the driver types 1 to 11
        CarSetupProfile WithCurrent(string now)
        {
            var p = SetupCatalog.For("Automobilista 2", "Ginetta G58 Gen2", "P1Gen2");
            p.Current[(SetupParam.AntiRollBar, Axle.Rear)] = now;
            SetupOverrides.Apply(p, path);
            SetupOverrides.ApplyOptions(p, path);
            return p;
        }
        SetupOverrides.SetOption(path, "Ginetta G58 Gen2", row.Param, row.Axle, available: true, low: "1", high: "11");
        var p2 = WithCurrent("1");
        Check(SetupOptions.Available(p2, row) && p2.Blocked(SetupParam.AntiRollBar, Axle.Rear, Adjust.Down)
              && !p2.Blocked(SetupParam.AntiRollBar, Axle.Rear, Adjust.Up),
              "tick again, range 1-11 and the game says 1: on its lowest step, softer is blocked, stiffer is not");
        Check(SetupOptions.Read(p2, "Automobilista 2", path).First(s => s.Row == row) is { Low: "1", High: "11", Current: "1" },
              "the range and the current value come back on the line");
        Check(WithCurrent("11").Blocked(SetupParam.AntiRollBar, Axle.Rear, Adjust.Up), "on 11 of 1-11: stiffer is blocked");
        Check(!WithCurrent("6").Blocked(SetupParam.AntiRollBar, Axle.Rear, Adjust.Down), "on 6 of 1-11: no limit");
        Check(SetupOptions.LimitAt("1.40 bar", "1.40", "2.20 bar") == SetupLimit.AtMin && SetupOptions.LimitAt("-3.5 deg", "-3.5", "0") == SetupLimit.AtMin
              && SetupOptions.LimitAt("55.0 / 45.0", "45", "60") == null && SetupOptions.LimitAt(null, "1", "2") == null,
              "values as the garage writes them, with units and signs"); 
    }
    finally { File.Delete(path); }
}

Console.WriteLine(failures == 0 ? "ALL OK" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
