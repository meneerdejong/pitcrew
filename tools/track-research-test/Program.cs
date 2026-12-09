using System.Text.Json;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Services.TrackLimits;

var root = Path.Combine(Path.GetTempPath(), "pitcrew-track-research-test-" + Guid.NewGuid().ToString("N"));
try
{
    string path;
    using (var recorder = new TrackResearchRecorder(root))
    {
        path = recorder.Path;
        var t = new TelemetryData { TrackName = "Monza", CarName = "Test", TyresOut = -1, Speed = float.NaN,
            WorldPosition = [1, 2, 3], TrackLimits = new TrackLimitTelemetry { Source = "test", WheelsOutside = 2 } };
        recorder.Record("AC", t, null, false);
        t.WorldPosition[0] = 999;
        t.TrackLimits.WheelsOutside = 4;
        recorder.Record("AMS2", null, "Loading", false);
    }
    var lines = File.ReadAllLines(path).Select(s => JsonDocument.Parse(s)).ToArray();
    void Check(bool ok, string text) { if (!ok) throw new Exception(text); }
    Check(lines.Length == 4, "header, two frames, footer");
    var frame = lines[1].RootElement;
    Check(frame.GetProperty("game").GetString() == "AC", "first game");
    Check(frame.GetProperty("world_position")[0].GetSingle() == 1, "snapshot is immutable");
    Check(frame.GetProperty("track_limits").GetProperty("WheelsOutside").GetInt32() == 2, "nested snapshot is immutable");
    Check(frame.GetProperty("speed_m_s").ValueKind == JsonValueKind.Null, "non-finite value remains unknown");
    Check(frame.GetProperty("tyres_out").ValueKind == JsonValueKind.Null, "unknown tyres remain unknown");
    Check(lines[2].RootElement.GetProperty("game").GetString() == "AMS2" && !lines[2].RootElement.GetProperty("connected").GetBoolean(), "game switch and gap");
    Check(lines[3].RootElement.GetProperty("dropped").GetInt64() == 0, "no samples lost");
    foreach (var line in lines) line.Dispose();
    Console.WriteLine("Track research recording checks passed.");
}
finally { Directory.Delete(root, true); }
