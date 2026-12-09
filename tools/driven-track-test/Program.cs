using PitCrewSharp.Services;

string root = Path.Combine(Path.GetTempPath(), "pitcrew-driven-track-test-" + Guid.NewGuid().ToString("N"));
try
{
    using var store = new LocalTelemetryStore();
    void Check(bool ok, string why) { if (!ok) throw new Exception(why); }
    Check(store.Initialize(root), "database initialization");
    store.StartSession("Unlisted circuit", "Car", "Practice", trackVariation: "GP", trackLength: 1000, gameName: "Game A");
    for (int i = 1; i < 200; i++)
    {
        double theta = 2 * Math.PI * i / 200;
        store.SaveTelemetry(new TelemetryRecord { Lap = 0, LapTime = i * .5f, LapDistance = i * 5,
            WorldPosition = [(float)(159 * Math.Cos(theta)), 0, (float)(159 * Math.Sin(theta))] });
    }
    store.SaveLapTime(1, 100, null, null, null, true);
    store.EndSession();
    store.StartSession("Unlisted circuit", "Car", "Practice", trackVariation: "Invalid", trackLength: 1000, gameName: "Game A");
    for (int i = 1; i < 200; i++)
    {
        double theta = 2 * Math.PI * i / 200;
        store.SaveTelemetry(new TelemetryRecord { Lap = 0, LapTime = i * .5f, LapDistance = i * 5,
            WorldPosition = [(float)(159 * Math.Cos(theta)), 0, (float)(159 * Math.Sin(theta))] });
    }
    store.SaveLapTime(1, 100, null, null, null, false);
    store.EndSession();
    Check(store.LoadDrivenTrackShape("Game A", "Unlisted circuit", "Invalid") == null, "invalid lap is excluded");
    var shape = store.LoadDrivenTrackShape("Game A", "Unlisted circuit", "GP");
    Check(shape != null && shape.Points.Count > 100, "complete lap loads");
    Check(store.LoadDrivenTrackShape("Game B", "Unlisted circuit", "GP") == null, "different game must not match");
    Check(store.LoadDrivenTrackShape("Game A", "Unlisted circuit", "") == null, "empty layout must not match GP");
    Check(store.LoadDrivenTrackShape("Game A", "Unlisted circuit", "Short") == null, "other layout must not match");
    var flat = Enumerable.Range(1, 199).Select(i => new LocalLapPositionPoint { X = 0, Z = 0, Dist = i * 5 }).ToList();
    Check(!LocalTelemetryStore.IsCompleteDrivenTrackShape(flat, 1000), "zero positions must not look complete");
    var broken = shape!.Points.ToList();
    broken[90].X += 1000;
    Check(!LocalTelemetryStore.IsCompleteDrivenTrackShape(broken, 1000), "teleport must be rejected");
    Check(!LocalTelemetryStore.IsCompleteDrivenTrackShape(shape.Points.Take(100).ToList(), 1000), "partial lap must be rejected");
    Console.WriteLine("Driven track checks passed.");
}
finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
