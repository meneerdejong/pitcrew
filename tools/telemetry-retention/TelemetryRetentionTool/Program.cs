using PitCrewSharp.Services;

// Usage: <telemetry.db> [--apply] [--days N] [--no-vacuum]. Without --apply nothing changes.
if (args.Length == 0 || !File.Exists(args[0]))
{
    Console.WriteLine("usage: TelemetryRetentionTool <telemetry.db> [--apply] [--days N] [--no-vacuum]");
    return 1;
}
bool apply = args.Contains("--apply");
int days = TelemetryRetention.KeepDays;
int i = Array.IndexOf(args, "--days");
if (i >= 0 && i + 1 < args.Length) days = int.Parse(args[i + 1]);

var watch = System.Diagnostics.Stopwatch.StartNew();
var r = TelemetryRetention.Run(args[0], apply, days, vacuum: !args.Contains("--no-vacuum"), log: Console.WriteLine);
string verb = apply ? "removed" : "would remove";
Console.WriteLine($"{(apply ? "APPLY" : "DRY RUN")}: {verb} {r.Rows:N0} telemetry rows from {r.Sessions} sessions older than {days} days " +
    $"(fastest lap kept in {r.KeptLaps}); {r.WaitingForSync} sessions wait for upload; {verb} old pictures from {r.PicturePasses:N0} corner passes; " +
    $"file {r.BytesBefore / 1048576.0:N0} -> {r.BytesAfter / 1048576.0:N0} MB; {watch.Elapsed.TotalSeconds:N0} s");
return 0;
