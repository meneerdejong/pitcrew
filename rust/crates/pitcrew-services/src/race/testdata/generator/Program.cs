// Makes the golden files of the Rust port of the field, the recording and the replay
// (rust/crates/pitcrew-services/src/race/testdata), from the real C# classes. See ..\README.md.
//
//   dotnet run --project <copy>\RaceGen.csproj -c Release -p:PitCrewRepo=<App> -- <testdata folder> <check folder>
//
// <check folder> (outside the repository) gets the tapes and golden files of the commentary simulations again: they
// must be byte for byte those of commentary/testdata, or the frames written here do not belong to those tapes.
using System.Globalization;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
string outDir = args.Length > 0 ? args[0] : ".";
string checkDir = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "pitcrew-racegen-check");
Directory.CreateDirectory(outDir);
string only = args.Length > 2 ? args[2] : "";

if (only is "" or "commentary") CommentaryGen.Run(outDir, checkDir);
if (only is "" or "race") RaceGen.Run(outDir, checkDir);
return 0;
