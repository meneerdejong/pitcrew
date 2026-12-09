using System.Numerics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.TrackLimits;
using PitCrewSharp.Services.PaintBooth;

int failures = 0;
void Check(bool ok, string label) { Console.WriteLine((ok ? "OK " : "FAIL ") + label); if (!ok) failures++; }
byte[] Aiw(int declared = 3, double width = 4) => Encoding.UTF8.GetBytes("number_waypoints=" + declared + "\n[Waypoint]\ntimes=(1,2)\n" + string.Join("\n", Enumerable.Range(0, 3).Select(i =>
    $"wp_pos=({(i == 1 ? 10 : 0)},0,{(i == 2 ? 10 : 0)})\nwp_perp=(0,0,1)\nwp_width=({width.ToString(System.Globalization.CultureInfo.InvariantCulture)},5)\nwp_dwidth=(8,8)\nwp_score=(0,{i * 10})\nwp_branchID=(0)\nWP_PTRS=({(i + 2) % 3},{(i + 1) % 3},-1,0)")));
byte[] Gcl(bool overlap = true, bool vertical = false, bool badReference = false, uint flag = 1, bool raisedOverlap = false)
{
    using var memory = new MemoryStream(); using var w = new BinaryWriter(memory);
    int count = overlap ? 2 : 1;
    w.Write(0x10000001u); w.Write((uint)count); w.Write(100f); w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1u); w.Write(1u);
    for (int i = 0; i < count; i++)
    {
        var vertices = vertical ? new[] { 0f, 0f, 0f, 0f, 10f, 0f, 0f, 0f, 10f } : new[] { 0f, 0f, 0f, 10f, 0f, 0f, 0f, 0f, 10f };
        if (raisedOverlap && i == 1) vertices[1] = vertices[4] = vertices[7] = 10;
        foreach (float x in vertices) w.Write(x);
        w.Write(i == 0 ? flag : 2u);
    }
    w.Write((uint)count); w.Write(0u); w.Write(0u); w.Write(0f); w.Write(0f); w.Write(0f); w.Write(10f);
    for (int i = 0; i < count; i++) w.Write(badReference ? (uint)count : (uint)i);
    return memory.ToArray();
}
var geometry = Ams2TrackGeometry.Parse(Aiw(), Gcl(), "fixture-A");
var hit = geometry.Query(new Vector3(2, .5f, 2));
Check(geometry.HasAiCorridor && geometry.HasCutMesh && geometry.Anomalies.Count == 0, "valid synthetic AIW and full GCL grid accepted");
Check(hit.Flags!.SequenceEqual(new uint[] { 1, 2 }) && hit.TriangleMatches == 2, "all overlapping GCL flags retained");
Check(hit.MinimumHeightDeltaM == .5 && hit.MaximumHeightDeltaM == .5, "height deltas retained without rejecting layers");
Check(hit.AiLeftM == 4 && hit.AiRightM == 5 && hit.LateralM == 2, "source corridor values and perpendicular projection retained");
Check(geometry.Query(new Vector3(20, 0, 20)).Flags is { Length: 0 }, "outside a loaded mesh differs from unavailable mesh");
Check(geometry.Source.Contains(Ams2TrackGeometry.Hash(Aiw())) && geometry.Source.Contains(Ams2TrackGeometry.Hash(Gcl())), "source identity binds exact AIW and GCL input bytes");
var partial = Ams2TrackGeometry.Parse(Aiw(4), Gcl(), "fixture-B");
Check(!partial.HasAiCorridor && partial.HasCutMesh && partial.Anomalies.Single().Contains("Declared count"), "count anomaly preserved; valid GCL survives without invented AI widths");
var negative = Ams2TrackGeometry.Parse(Aiw(width: -1), Gcl(), "fixture-C");
Check(!negative.HasAiCorridor && negative.HasCutMesh && negative.Query(Vector3.Zero).AiLeftM == null, "negative source width is not repaired or replaced");
var badGrid = Ams2TrackGeometry.Parse(Aiw(), Gcl(badReference: true), "fixture-D");
Check(badGrid.HasAiCorridor && !badGrid.HasCutMesh && badGrid.Query(Vector3.Zero).Flags == null, "invalid spatial index rejected while corridor remains available");
var truncated = Ams2TrackGeometry.Parse(Aiw(), Gcl()[..40], "fixture-E");
Check(!truncated.HasCutMesh, "truncated GCL table rejected");
var vertical = Ams2TrackGeometry.Parse(Aiw(), Gcl(overlap: false, vertical: true), "fixture-F");
Check(vertical.HasCutMesh && vertical.Query(Vector3.Zero).TriangleMatches == 0, "valid vertical triangle preserved but excluded from XZ containment");
var unknown = Ams2TrackGeometry.Parse(Aiw(), Gcl(overlap: false, flag: uint.MaxValue), "fixture-G");
Check(unknown.Query(new Vector3(2, 0, 2)).Flags!.Single() == uint.MaxValue, "unknown source flag is retained without legal interpretation");
try { geometry.Query(new Vector3(float.NaN, 0, 0)); Check(false, "nonfinite query rejected"); } catch (ArgumentOutOfRangeException) { Check(true, "nonfinite query rejected"); }
try { Ams2TrackGeometry.Parse([], [], "invalid"); Check(false, "fully invalid inputs rejected"); } catch (InvalidDataException) { Check(true, "fully invalid inputs rejected"); }

// Two main-line segments cross in XZ but are ten metres apart in height.
var bridgeAiw = Encoding.UTF8.GetBytes("number_waypoints=4\n[Waypoint]\n" + string.Join("\n", Enumerable.Range(0, 4).Select(i =>
    $"wp_pos=({(i is 1 or 2 ? 10 : 0)},{(i >= 2 ? 10 : 0)},0)\nwp_perp=(0,0,1)\nwp_width=({(i >= 2 ? 8 : 3)},5)\nwp_dwidth=(8,8)\nwp_score=(0,{i * 10})\nwp_branchID=(0)\nWP_PTRS=({(i + 3) % 4},{(i + 1) % 4},-1,0)")));
var bridge = Ams2TrackGeometry.Parse(bridgeAiw, Gcl(raisedOverlap: true), "synthetic-bridge").Query(new(5, 10, 2));
Check(bridge.AiLeftM == 8 && bridge.Ai3dDistanceM == 2 && bridge.AiHeightDeltaM == 0, "3D projection chooses the upper corridor at a bridge instead of the XZ-tied lower segment");
Check(bridge.AiProjectionSegmentDiffers == true && bridge.AiXzOnlyHeightDeltaM == 10 && bridge.AiXzOnlyDistanceM == 2 && bridge.AiSecond3dDistanceM > 5, "projection height/disagreement/second-segment quality remains explicit");
Check(bridge.Flags!.SequenceEqual(new uint[] { 1, 2 }) && bridge.MinimumHeightDeltaM == 0 && bridge.MaximumHeightDeltaM == 10, "GCL still retains all XZ layers and height deltas independently of AIW 3D selection");

byte[] Compressed(byte[] input, bool zlib)
{
    using var memory = new MemoryStream();
    using (Stream stream = zlib ? new ZLibStream(memory, CompressionLevel.SmallestSize, leaveOpen: true) : new DeflateStream(memory, CompressionLevel.SmallestSize, leaveOpen: true)) stream.Write(input);
    return memory.ToArray();
}
var expanding = new byte[1024 * 1024]; Array.Fill(expanding, (byte)17);
foreach (bool zlib in new[] { true, false })
{
    var compressed = Compressed(expanding, zlib);
    Check(Ams2Pak.DecodeCompressed(compressed, expanding.Length).SequenceEqual(expanding), $"{(zlib ? "zlib" : "deflate")} exact-size decoding succeeds");
    try { Ams2Pak.DecodeCompressed(compressed, 4096); Check(false, "bounded expansion rejects oversize payload"); }
    catch (IOException ex) { Check(ex.Message.Contains("byte limit"), $"{(zlib ? "zlib" : "deflate")} highly compressed output stopped before the decoded-byte cap is exceeded"); }
}
Check(Ams2Pak.DecodeCompressed(Compressed([], true), 0).Length == 0, "empty decoded member permits a zero-byte limit");
try { Ams2Pak.DecodeCompressed([], -1); Check(false, "negative decoded bound rejected"); } catch (ArgumentOutOfRangeException) { Check(true, "negative decoded bound rejected"); }

using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
using var service = new Ams2TrackGeometryService(() => { entered.Set(); release.Wait(); return null; });
TelemetryData Frame(string track) => new() { TrackName = track, TrackVariation = track, GameState = GameState.IngamePlaying, TrackLimits = new() { Source = "AMS2.sharedmemory" }, WorldPosition = [0, 0, 0] };
var first = Frame("track-A"); var watch = System.Diagnostics.Stopwatch.StartNew(); service.Enrich(first); watch.Stop();
Check(watch.ElapsedMilliseconds < 100 && first.TrackLimits!.GeometryKind == "", "first frame schedules IO without waiting for blocked loader");
Check(entered.Wait(2000), "background loader entered");
service.Enrich(Frame("track-B")); service.ClearCache(); release.Set(); await Task.Delay(100);
Check(service.Status == GeometryLoadStatus.Idle, "old in-flight result cannot publish after track switch and cache generation reset");
service.Dispose(); Check(service.Status == GeometryLoadStatus.Disposed, "dispose prevents background publication");
var names = new[] { "Spa-Francorchamps_2022_Physics.bff", "Spa-Francorchamps_2022_RX_Physics.bff" };
Check(Ams2TrackGeometryService.MatchArchiveNames(names, "Spa_Francorchamps_2022").SequenceEqual(new[] { names[0] }), "hyphen/underscore layout resolves uniquely without selecting RX");
Check(Ams2TrackGeometryService.MatchArchiveNames(names, "Spa_Francorchamps_2021").Length == 0, "different year does not match");
Check(Ams2TrackGeometryService.MatchArchiveNames(new[] { "a-b_Physics.bff", "a_b_Physics.bff" }, "a_b").SequenceEqual(new[] { "a_b_Physics.bff" }), "exact name wins over fallback");
Check(Ams2TrackGeometryService.MatchArchiveNames(new[] { "a-b_c_Physics.bff", "a_b-c_Physics.bff" }, "a_b_c").Length == 2, "ambiguous separator fallback is rejected");
using var absent = new Ams2TrackGeometryService(() => null); absent.Enrich(Frame("track-C"));
for (int i = 0; i < 100 && absent.Status == GeometryLoadStatus.Loading; i++) await Task.Delay(10);
Check(absent.Status == GeometryLoadStatus.GameNotFound, "missing installation is explicit and leaves geometry unknown");
using var failed = new Ams2TrackGeometryService(() => throw new NotSupportedException("synthetic loader failure")); failed.Enrich(Frame("track-D"));
for (int i = 0; i < 100 && failed.Status == GeometryLoadStatus.Loading; i++) await Task.Delay(10);
Check(failed.Status == GeometryLoadStatus.Failed && failed.StatusDetail == nameof(NotSupportedException), "unexpected loader exception completes with Failed rather than stranding Loading");

if (args.Length == 3 && args[0] == "--installed-spa")
{
    using var spa = new Ams2TrackGeometryService(() => args[1]);
    var t = new TelemetryData { TrackName = "SpaFrancorchamps", TrackVariation = "Spa_Francorchamps_2022",
        GameState = GameState.IngamePlaying, TrackLimits = new(), WorldPosition = [0, 0, 0] };
    spa.Enrich(t);
    for (int i = 0; i < 300 && spa.Status == GeometryLoadStatus.Loading; i++) await Task.Delay(100);
    Check(spa.Status == GeometryLoadStatus.Ready, "actual Spa archive loads using the observed layout identifier: " + spa.Status + " " + spa.StatusDetail);
    int selected = 0, matched = 0, inCorridor = 0, seen = 0; var distances = new List<double>();
    foreach (string line in File.ReadLines(args[2]))
    {
        if (++seen > 500000 || selected >= 500) break;
        using var json = JsonDocument.Parse(line); var r = json.RootElement;
        if (!r.TryGetProperty("kind", out var kind) || kind.GetString() != "frame" ||
            !r.TryGetProperty("game", out var game) || game.GetString() != "AMS2" ||
            !r.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String || state.GetString() != "IngamePlaying" ||
            !r.TryGetProperty("layout", out var layout) || layout.ValueKind != JsonValueKind.String || layout.GetString() != "Spa_Francorchamps_2022" ||
            !r.TryGetProperty("world_position", out var pos) || pos.ValueKind != JsonValueKind.Array || pos.GetArrayLength() != 3) continue;
        if (seen % 15 != 0) continue;
        if (!pos.EnumerateArray().All(x => x.ValueKind == JsonValueKind.Number && x.TryGetSingle(out var n) && float.IsFinite(n))) continue;
        t.WorldPosition = pos.EnumerateArray().Select(x => x.GetSingle()).ToArray();
        t.TrackLimits = new(); spa.Enrich(t); selected++;
        var data = t.TrackLimits;
        if (data.Channels.TryGetValue("ams2.gcl.reference_match_count", out var count) && count > 0) matched++;
        if (data.AiLeftM is double left && data.AiRightM is double right && data.GeometryLateralM is double lateral && lateral >= -left && lateral <= right) inCorridor++;
        if (data.Channels.TryGetValue("ams2.aiw.nearest_xyz_distance_m", out var dist)) distances.Add(dist);
    }
    distances.Sort();
    Check(selected > 100 && distances.Count == selected, "recorded Spa positions are queried using the matched geometry");
    Console.WriteLine($"Spa sample: {selected} frames; {matched} reference points match a GCL triangle; {inCorridor} inside source AI corridor; median nearest XYZ distance {(distances.Count == 0 ? -1 : distances[distances.Count/2]):F2} m. Not a legal-boundary test.");
}
else if (args.Length >= 2)
{
    var actual = Ams2TrackGeometry.Parse(File.ReadAllBytes(args[0]), File.ReadAllBytes(args[1]), "private-local-validation");
    if (actual.Anomalies.Count > 0) Console.WriteLine("Actual source diagnostics: " + string.Join("; ", actual.Anomalies));
    Check(actual.HasAiCorridor && actual.HasCutMesh && actual.Anomalies.Count == 0, "private shipped assets pass actual runtime parser; no geometry exported");
    if (args.Length >= 4)
    {
        using var expected = JsonDocument.Parse(File.ReadAllText(args[3]));
        Check(Ams2TrackGeometry.Hash(File.ReadAllBytes(args[2])) == expected.RootElement.GetProperty("snapshot").GetProperty("source_prefix_sha256").GetString(), "private comparison uses the same immutable capture identity");
        int count = 0, differingSegments = 0; double maxHorizontalPenalty = 0; bool validDistances = true;
        var flagCounts = new Dictionary<string, int>();
        foreach (string line in File.ReadLines(args[2]))
        {
            using var record = JsonDocument.Parse(line); var row = record.RootElement;
            if (row.GetProperty("kind").GetString() != "frame") continue;
            var d = row.GetProperty("data");
            if (d.GetProperty("game_state").GetString() != "IngamePlaying" || !d.GetProperty("source_advanced").GetBoolean() || d.GetProperty("viewing_other_car").GetBoolean()
                || d.GetProperty("track").GetString() != "Monza" || d.GetProperty("layout").GetString() != "Monza_2005") continue;
            var p = d.GetProperty("world_position"); var o = actual.Query(new(p[0].GetSingle(), p[1].GetSingle(), p[2].GetSingle())); count++;
            if (o.AiProjectionSegmentDiffers == true) differingSegments++;
            maxHorizontalPenalty = Math.Max(maxHorizontalPenalty, o.AiDistanceM!.Value - o.AiXzOnlyDistanceM!.Value);
            double xzCandidate3d = Math.Sqrt(o.AiXzOnlyDistanceM.Value * o.AiXzOnlyDistanceM.Value + o.AiXzOnlyHeightDeltaM!.Value * o.AiXzOnlyHeightDeltaM.Value);
            validDistances &= o.Ai3dDistanceM <= xzCandidate3d + 1e-5 && o.Ai3dDistanceM >= o.AiDistanceM - 1e-5;
            string key = string.Join(",", o.Flags!); flagCounts[key] = flagCounts.GetValueOrDefault(key) + 1;
        }
        var all = expected.RootElement.GetProperty("all_active");
        bool sameFlags = all.GetProperty("center_gcl_flag_set_counts").EnumerateArray().All(item => flagCounts.GetValueOrDefault(string.Join(",", item.GetProperty("flags").EnumerateArray().Select(x => x.GetUInt32()))) == item.GetProperty("count").GetInt32());
        Check(count == all.GetProperty("count").GetInt32() && validDistances, "private Monza capture: 3D selection is no worse in XYZ than the independently projected XZ candidate");
        Check(sameFlags && flagCounts.Values.Sum() == count, "private Monza capture: all GCL classifications match the unchanged independent research summary");
        Console.WriteLine($"Private comparison: {count} active frames, {differingSegments} XYZ/XZ segment differences, maximum horizontal-distance change {maxHorizontalPenalty:F6}m; no geometry or points exported.");
    }
}
Console.WriteLine(failures == 0 ? "ALL PASSED" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
