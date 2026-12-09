// setup-files: read and write the setups of the games PitCrew supports (PitCrew.Core/Setup/Files).
//
//   setup-files                       self-test: every format from samples, then every setup on this computer, in memory
//   setup-files games                 which games, where their setups are, and what can be read
//   setup-files list                  every setup file found on this computer
//   setup-files show <file>           the values of one setup ([default] = LMU's commented default)
//   setup-files set <file> key=value [key=value...] --as <name>
//                                     writes a NEW setup next to <file>; the original is not touched
//
// The self-test never writes in a game's folder: the real files are only read, changed in memory and read back.
using System.Text;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.Setup.Files;

int failures = 0;
void Check(bool ok, string what)
{
    if (!ok) { failures++; Console.WriteLine("FAIL " + what); }
}

switch (args.FirstOrDefault())
{
    case "games":
        foreach (var s in SetupFiles.Support)
            Console.WriteLine($"{(s.Format == null ? "no " : "yes")}  {s.Game,-28} {s.Note}");
        return 0;
    case "list":
        foreach (var f in SetupFiles.FindAll()) Console.WriteLine(f);
        return 0;
    case "show" when args.Length > 1:
    {
        var setup = SetupFiles.Load(args[1]);
        Console.WriteLine($"{setup.Game} | car '{setup.Car}' | track '{setup.Track}' | {setup.Values.Count} values");
        foreach (var v in setup.Values)
            Console.WriteLine($"  {v}" + (v.Param is { } p ? $"   -> {p}{(v.Axle == Axle.Both ? "" : " " + v.Axle)}" : ""));
        return 0;
    }
    case "set" when args.Length > 3:
    {
        var setup = SetupFiles.Load(args[1]);
        int asAt = Array.IndexOf(args, "--as");
        if (asAt < 0 || asAt + 1 >= args.Length) { Console.Error.WriteLine("Give the new setup a name: --as <name>"); return 2; }
        foreach (var pair in args[2..asAt])
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0) { Console.Error.WriteLine($"'{pair}' is not key=value"); return 2; }
            setup.Set(pair[..eq], pair[(eq + 1)..]);
        }
        Console.WriteLine("Written: " + SetupFiles.SaveAs(setup, args[asAt + 1]));
        return 0;
    }
    case null:
    case "test":
        break;
    default:
        Console.Error.WriteLine("usage: setup-files [games | list | show <file> | set <file> key=value... --as <name>]");
        return 2;
}

// ---- Samples: one of every format, as the games write them -------------------------------------------------------------

byte[] B(string s) => Encoding.Latin1.GetBytes(s);

// Assetto Corsa
{
    var src = "[CAMBER_LF]\r\nVALUE=-27\r\n\r\n[ARB_FRONT]\r\nVALUE=45000\r\n\r\n[CAR]\r\nMODEL=mclaren_720s_gt3_evo\r\n\r\n[WING_1]\r\nVALUE=3\r\n";
    var f = SetupFiles.Parse(B(src), SetupFormat.AcIni);
    Check(f.ToBytes().SequenceEqual(B(src)), "AC: unchanged file comes back the same");
    Check(f.Car == "mclaren_720s_gt3_evo", "AC: car from [CAR] MODEL");
    Check(f.Find("CAMBER_LF") is { Param: SetupParam.Camber, Axle: Axle.Front, Number: -27 }, "AC: camber LF");
    Check(f.Find("WING_1") is { Param: SetupParam.FrontWing, Axle: Axle.Front }, "AC: WING_1 is the front wing");
    f.Set("CAMBER_LF", "-30");
    var g = SetupFiles.Parse(f.ToBytes(), SetupFormat.AcIni);
    Check(g.Get("CAMBER_LF") == "-30" && g.Get("ARB_FRONT") == "45000", "AC: change read back, rest the same");
    Check(Encoding.Latin1.GetString(f.ToBytes()) == src.Replace("VALUE=-27", "VALUE=-30"), "AC: only that value changed");
    Check(Throws(() => f.Set("CAMBER_LF", "-2.5")), "AC: a click cannot be 2.5");
    Check(Throws(() => f.Set("NO_SUCH", "1")), "AC: unknown key refused");
}

// ACC
{
    var src = "{\n\t\"carName\": \"bmw_m4_gt3\",\n\t\"basicSetup\":\n\t{\n\t\t\"tyres\":\n\t\t{\n\t\t\t\"tyreCompound\": 0,\n\t\t\t\"tyrePressure\": [ 73, 74, 68, 68 ]\n\t\t},\n\t\t\"alignment\": { \"staticCamber\": [ -3.5722627639770508, -3.5 ] }\n\t},\n\t\"advancedSetup\": { \"aeroBalance\": { \"brakeDuct\": [ 3, 2 ] }, \"pitStrategy\": [ { \"tyres\": { \"tyrePressure\": [ 50, 50, 52, 52 ] } } ] }\n}";
    var f = SetupFiles.Parse(Encoding.UTF8.GetBytes(src), SetupFormat.AccJson);
    Check(f.ToBytes().SequenceEqual(Encoding.UTF8.GetBytes(src)), "ACC: unchanged file comes back the same");
    Check(f.Car == "bmw_m4_gt3", "ACC: car from carName");
    Check(f.Find("basicSetup.tyres.tyrePressure[2]") is { Param: SetupParam.TyrePressure, Axle: Axle.Rear, Number: 68 }, "ACC: pressure LR");
    Check(f.Find("advancedSetup.aeroBalance.brakeDuct[1]") is { Param: SetupParam.BrakeDucts, Axle: Axle.Rear }, "ACC: rear duct");
    Check(f.Find("advancedSetup.pitStrategy[0].tyres.tyrePressure[0]") is { Param: null }, "ACC: pit-stop tyres are not the setup");
    f.Set("basicSetup.tyres.tyrePressure[0]", "70");
    f.Set("carName", "bmw \"m4\"");
    var g = SetupFiles.Parse(f.ToBytes(), SetupFormat.AccJson);
    Check(g.Get("basicSetup.tyres.tyrePressure[0]") == "70" && g.Get("basicSetup.tyres.tyrePressure[1]") == "74", "ACC: change read back");
    Check(g.Get("carName") == "bmw \"m4\"", "ACC: text is escaped");
    Check(g.Get("basicSetup.alignment.staticCamber[0]") == "-3.5722627639770508", "ACC: other numbers keep their spelling");
}

// LMU
{
    var src = "VehicleClassSetting=\"992S_PC\"\r\n//VEH=C:\\X.VEH\r\n//Note: settings commented out if using the default\r\n[SUSPENSION]\r\n//FrontAntiSwaySetting=6//60 N/mm\r\nRearAntiSwaySetting=2//20 N/mm\r\n[FRONTLEFT]\r\nCamberSetting=30//-2.5 deg\r\n[GENERAL]\r\nNotes=\"\"\r\n";
    var f = SetupFiles.Parse(B(src), SetupFormat.LmuSvm);
    Check(f.ToBytes().SequenceEqual(B(src)), "LMU: unchanged file comes back the same");
    Check(f.Find("VEH") == null && f.Find("Note: settings commented out if using the default") == null, "LMU: comments are not settings");
    var arb = f.Find("SUSPENSION/FrontAntiSwaySetting");
    Check(arb is { IsDefault: true, Raw: "6", Shown: "60 N/mm", Param: SetupParam.AntiRollBar, Axle: Axle.Front }, "LMU: commented default read");
    Check(f.Find("FRONTLEFT/CamberSetting") is { Param: SetupParam.Camber, Axle: Axle.Front }, "LMU: camber front");
    f.Set("SUSPENSION/FrontAntiSwaySetting", "7");
    var text = Encoding.Latin1.GetString(f.ToBytes());
    Check(text.Contains("\r\nFrontAntiSwaySetting=7\r\n"), "LMU: written default is un-commented, stale shown text dropped");
    Check(text.Contains("RearAntiSwaySetting=2//20 N/mm"), "LMU: other lines untouched");
    var g = SetupFiles.Parse(f.ToBytes(), SetupFormat.LmuSvm);
    Check(g.Find("SUSPENSION/FrontAntiSwaySetting") is { IsDefault: false, Raw: "7" }, "LMU: change read back");
    // What Carlo makes of it: a commented setting on step 6 is adjustable (it has at least seven steps), one on step 0 may
    // be the only step, a "Fixed" one is not.
    var carlo = SetupFileReader.ParseSvm((src + "[FRONTWING]\r\n//FWSetting=0//Standard\r\nGear1Setting=0//Fixed\r\n").Split("\r\n"), "", "");
    Check(carlo.Has(SetupParam.AntiRollBar) && carlo.CurrentValue(SetupParam.AntiRollBar, Axle.Front) == "60 N/mm",
          "Carlo/LMU: anti-roll bar on its default is adjustable");
    Check(carlo.Has(SetupParam.Camber) && !carlo.Has(SetupParam.FrontWing) && !carlo.Has(SetupParam.GearRatios),
          "Carlo/LMU: default on step 0 and Fixed are not counted");
    var h = SetupFiles.Parse(B(src), SetupFormat.LmuSvm);
    h.Set("SUSPENSION/FrontAntiSwaySetting", "6");
    Check(Encoding.Latin1.GetString(h.ToBytes()).Contains("\r\nFrontAntiSwaySetting=6\r\n"), "LMU: setting the default explicitly un-comments it");
}

// RBR
{
    var src = "((\"CarSetup\"\n  Car\n  (\"Car\"\n   MaxSteeringLock\t\t1.25\n   FrontRollBarStiffness\t6000\n   )\n  Drive\n  (\":-D\"\n   CenterSpeedMapVelocity_00\t0.00\t\tCenterSpeedMapFactor_00\t0.0\n   GearId0\t1\n   )\n  SpringDamperLF\n  (\":-D\"\n   SpringStiffness\t45000\n   )\n))\n";
    var f = SetupFiles.Parse(B(src), SetupFormat.RbrLsp);
    Check(f.ToBytes().SequenceEqual(B(src)), "RBR: unchanged file comes back the same");
    Check(f.Find("Car/FrontRollBarStiffness") is { Number: 6000, Param: SetupParam.AntiRollBar, Axle: Axle.Front }, "RBR: front bar");
    Check(f.Find("Drive/CenterSpeedMapFactor_00") is { Raw: "0.0" }, "RBR: two pairs on one line");
    Check(f.Find("SpringDamperLF/SpringStiffness") is { Param: SetupParam.Springs, Axle: Axle.Front }, "RBR: spring LF");
    f.Set("Car/FrontRollBarStiffness", "6500");
    f.Set("Car/MaxSteeringLock", "1.3");
    var g = SetupFiles.Parse(f.ToBytes(), SetupFormat.RbrLsp);
    Check(g.Get("Car/FrontRollBarStiffness") == "6500" && g.Get("Car/MaxSteeringLock") == "1.3" && g.Get("Drive/GearId0") == "1", "RBR: change read back");
    Check(Throws(() => SetupFiles.Parse(B("((\"CarSetup\" Car (\"Car\" A 1)"), SetupFormat.RbrLsp)), "RBR: unclosed bracket refused");
    var padded = SetupFiles.Parse(B(src.TrimEnd('\n') + "        )\n\0\0\0"), SetupFormat.RbrLsp);
    Check(padded.Get("Car/FrontRollBarStiffness") == "6000", "RBR: an extra ')' and NUL padding at the end are the game's own");
    Check(Throws(() => SetupFiles.Parse(B(") A 1"), SetupFormat.RbrLsp)), "RBR: a stray ')' before the setup is refused");
}

// BeamNG
{
    var src = "{\n  \"format\":2,\n  \"model\":\"pickup\",\n  \"parts\":{\"pickup_ABS\":\"\"},\n  \"vars\":{\"$camber_F\":-0.5,\"$tirepressure_F\":30}\n}";
    var f = SetupFiles.Parse(Encoding.UTF8.GetBytes(src), SetupFormat.BeamNgPc);
    Check(f.ToBytes().SequenceEqual(Encoding.UTF8.GetBytes(src)), "BeamNG: unchanged file comes back the same");
    Check(f.Car == "pickup" && f.Find("vars.$camber_F") is { Number: -0.5 }, "BeamNG: vars read");
    f.Set("vars.$tirepressure_F", "28");
    Check(SetupFiles.Parse(f.ToBytes(), SetupFormat.BeamNgPc).Get("vars.$tirepressure_F") == "28", "BeamNG: change read back");
}

// AC EVO (bytes of the MX-5 Cup at Imola, first 40 bytes of the real file)
{
    byte[] src = Convert.FromHexString("0a2c0a0800d00447008009461" + "59a9969411a0a0d00008c42150000c842220f0d3333b33e15cdcc0c3f1d00002042");
    var f = SetupFiles.Parse(src, SetupFormat.AcEvoProto);
    Check(f.ToBytes().SequenceEqual(src), "ACE: unchanged file comes back the same");
    Check(f.Find("1.1[0]") is { Number: 34000 } && f.Find("1.1[1]") is { Number: 8800 }, "ACE: packed floats");
    Check(f.Find("1.2") is { } v && Math.Abs(v.Number!.Value - 14.6) < 1e-4, "ACE: float field");
    f.Set("1.3.1", "75");
    var g = SetupFiles.Parse(f.ToBytes(), SetupFormat.AcEvoProto);
    Check(g.ToBytes().Length == src.Length && g.Get("1.3.1") == "75" && g.Get("1.3.2") == "100", "ACE: change read back, same length");
}

// Not text: RaceRoom's encrypted .svm and AMS2's .vts are refused, not misread.
Check(Throws(() => SetupFiles.Parse(new byte[] { 0xff, 0x89, 0x00, 0x43, 0x04 }, SetupFormat.LmuSvm)), "binary .svm refused");
Check(SetupFiles.FormatFor(@"C:\Users\x\Documents\My Games\SimBin\RaceRoom Racing Experience\UserData\CarSetups\a\b\c.svm") == null, "RaceRoom .svm is not LMU");
Check(SetupFiles.FormatFor(@"C:\x\vehiclesetups_1_6\ts.vts") == null, "AMS2 .vts not readable");

// SaveAs and Overwrite, in a temporary folder of our own
{
    var dir = Path.Combine(Path.GetTempPath(), "pitcrew-setup-files-" + Guid.NewGuid().ToString("N"));
    var track = Path.Combine(dir, "ks_mazda_mx5_nd", "monza");
    Directory.CreateDirectory(track);
    var file = Path.Combine(track, "race.ini");
    File.WriteAllText(file, "[ABS]\nVALUE=1\n[CAR]\nMODEL=ks_mazda_mx5_nd\n");
    try
    {
        var f = SetupFiles.Load(file);
        Check(f.Car == "ks_mazda_mx5_nd" && f.Track == "monza", "Load: car and track from the folders");
        f.Set("ABS", "2");
        var copy = SetupFiles.SaveAs(f, "race PitCrew");
        Check(File.ReadAllText(copy).Contains("VALUE=2") && File.ReadAllText(file).Contains("VALUE=1"), "SaveAs: new file, original untouched");
        Check(Throws(() => SetupFiles.SaveAs(f, "race PitCrew")), "SaveAs: never replaces a file");
        Check(Throws(() => SetupFiles.SaveAs(f, "..\\up")), "SaveAs: no paths in the name");
        SetupFiles.Overwrite(f);
        Check(File.ReadAllText(file).Contains("VALUE=2") && File.ReadAllText(file + ".pitcrew.bak").Contains("VALUE=1"), "Overwrite: backup kept");
        Check(Throws(() => SetupFiles.Overwrite(f)), "Overwrite: refuses when the file changed since it was read");
    }
    finally { Directory.Delete(dir, true); }
}

Console.WriteLine($"samples: {(failures == 0 ? "ok" : failures + " failed")}");

// ---- Every setup on this computer, read only ---------------------------------------------------------------------------

int files = 0, read = 0, refused = 0;
var perGame = new SortedDictionary<string, (int Files, int Values)>();
foreach (var path in SetupFiles.FindAll())
{
    if (++files > 5000) break;  // a hard bound
    SetupFile f;
    try { f = SetupFiles.Load(path); }
    catch (SetupFormatException e) { refused++; Console.WriteLine($"refused {path}: {e.Message}"); continue; }
    read++;
    var (n, vals) = perGame.GetValueOrDefault(f.Game);
    perGame[f.Game] = (n + 1, vals + f.Values.Count);
    var original = File.ReadAllBytes(path);
    Check(f.ToBytes().SequenceEqual(original), $"{path}: unchanged comes back the same");

    // Change the first number in memory, read it back: that value changed and nothing else did.
    var target = f.Values.FirstOrDefault(v => v.Kind == SetupValueKind.Number);
    if (target == null) continue;
    var next = (target.Number!.Value + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
    try { f.Set(target.Key, next); }
    catch (SetupFormatException) { continue; }  // a varint that would grow a byte
    var g = SetupFiles.Parse(f.ToBytes(), f.Format, path);
    bool same = g.Values.Count == f.Values.Count
                && g.Values.Zip(f.Values).All(p => p.First.Key == p.Second.Key
                                                    && (p.First.Key == target.Key || p.First.Raw == p.Second.Raw));
    Check(same && double.Parse(g.Get(target.Key)!, System.Globalization.CultureInfo.InvariantCulture) == double.Parse(next, System.Globalization.CultureInfo.InvariantCulture),
          $"{path}: changing {target.Key} changes only that value");
    Check(File.ReadAllBytes(path).SequenceEqual(original), $"{path}: the game's file was not touched");
}
foreach (var (game, (n, vals)) in perGame) Console.WriteLine($"  {game,-28} {n,4} files, {vals,6} values");
Console.WriteLine($"this computer: {files} files, {read} read, {refused} refused");
Console.WriteLine(failures == 0 ? "ALL OK" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;

static bool Throws(Action a)
{
    try { a(); return false; }
    catch (SetupFormatException) { return true; }
}
