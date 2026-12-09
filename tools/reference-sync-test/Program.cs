// What the night knows, from the server into the player's own Reference folder (12 November 2026): ReferenceFiles (what is
// kept and where), ReferenceLapStore.SyncAsync / SyncCarLimitsAsync (when the server is asked), and the coaches' own readers
// finding it afterwards. A made-up server, a temporary folder, no game, no network.
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Services;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
int failed = 0, checks = 0;
void Check(string name, bool okay, string detail = "")
{
    checks++;
    if (!okay) failed++;
    Console.WriteLine($"{(okay ? "PASS" : "FAIL")} {name}{(okay || detail.Length == 0 ? "" : "  (" + detail + ")")}");
}
string root = Path.Combine(Path.GetTempPath(), "pitcrew-reference-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
Environment.SetEnvironmentVariable(AppLog.FolderVariable, Path.Combine(root, "logs"));

// --answer <file> <game> <track> <layout> <car>: a real answer of /api/reference/lap, saved to a file, kept and read back the
// way the app does it. For trying the server's side and the app's side on one real lap, without a game and without a login.
if (args.Length == 6 && args[0] == "--answer")
{
    try
    {
        string kept = Path.Combine(root, "Reference");
        using var real = JsonDocument.Parse(File.ReadAllText(args[1]));
        Check("the server's answer is kept", ReferenceFiles.Store(kept, real.RootElement));
        var realStore = new ReferenceLapStore(kept);
        var found = realStore.Find(args[2], args[3], args[4], args[5]);
        Check("the app's reader finds it", found != null, $"{args[2]} / {args[3]} / {args[4]} / {args[5]}");
        if (found != null)
        {
            using var realLap = realStore.Load(found);
            var samples = realLap == null ? null : RivalLap.Samples(realLap.Points, found.LapTime, 0f);
            Console.WriteLine($"     reference lap {found.LapTime:F3} from the fastest {found.FastLaps} of {found.Laps} laps, {found.Points} points, {found.File}");
            Check("the lap reads as points", realLap != null && realLap.Points.GetArrayLength() >= 50);
            var car = realStore.LoadIdeal(found);
            Check("the car's own lap reads", car != null, "no ideal lap in the answer");
            if (car != null)
                Console.WriteLine($"     the car's own lap {car.LapTime:F3} against {car.QuickLapTime:F3}, {car.Trust}, {car.Corners.Count} corners, {car.Points} points");
            // Not every answer has one (a server from before 12 November 2026, or a car and track the night could not combine)
            if (realStore.LoadCombined(found) is { } fastest)
                Console.WriteLine($"     the fastest corners together {fastest.LapTime:F3} against a best lap of {fastest.BestLapTime:F3}, {fastest.Trust}, " +
                                  $"{fastest.Laps} laps of {fastest.Drivers} drivers, {fastest.Pieces.Count} pieces, {fastest.Points} points");
            else Console.WriteLine("     no lap of the fastest corners in the answer");
        }
    }
    finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    Console.WriteLine(failed == 0 ? $"{checks} passed, 0 failed" : $"{checks - failed} passed, {failed} failed");
    return failed == 0 ? 0 : 1;
}
try
{
    // ── File names from the server ──
    foreach (var good in new[] { "Sim/Spa/GP/GT3.json", "Automobilista_2/Spa/Spa_2022/Porsche_911_GT3_R.json", "A\\B\\C\\D.json", "x.json" })
        Check($"a name as the night writes it is taken: {good}", ReferenceFiles.SafeRelative(good));
    foreach (var bad in new[] { "../x.json", "Sim/../../x.json", "/etc/x.json", "C:/x.json", "C:\\x.json", "Sim/Spa/GP/GT3.txt", "Sim//GT3.json",
                 "Sim/Spa/GP/.json/..", "", " ", "Sim/./GT3.json", "Sim/Spa /GT3.json", "a/b/c/d/e/f/g.json", "Sim/Spa/GP/G?T3.json", new string('a', 500) + ".json" })
        Check($"a name that could leave the folder or is no lap is refused: '{(bad.Length > 30 ? bad[..30] + "..." : bad)}'", !ReferenceFiles.SafeRelative(bad));

    // ── Keeping an answer ──
    string folder = Path.Combine(root, "Reference");
    JsonElement Answer(string car, string layout = "GP", bool ideal = true, int points = 60, string? file = null, double idealLap = 135.8,
        bool combined = true)
    {
        var sb = new StringBuilder();
        sb.Append("{\"success\":true,\"entry\":{\"game\":\"Sim\",\"track\":\"Spa\",\"variation\":\"").Append(layout).Append("\",\"car\":\"").Append(car)
          .Append("\",\"laps\":40,\"fast_laps\":4,\"drivers\":3,\"lap_time\":139.7,\"best_lap\":139.1,\"points\":").Append(points)
          .Append(",\"file\":").Append(JsonSerializer.Serialize(file ?? $"Sim/Spa/{layout}/{car}.json")).Append("},\"lap\":{\"game\":\"Sim\",\"track\":\"Spa\",\"variation\":\"")
          .Append(layout).Append("\",\"car\":\"").Append(car).Append("\",\"lap_time\":139.7,\"track_length\":6000.0,\"bin_m\":100,\"points\":[");
        for (int i = 0; i < points; i++)
            sb.Append(i > 0 ? "," : "").Append($"{{\"dist\":{50 + 100 * i},\"speed\":150.0,\"t\":1.0,\"b\":0.0,\"s\":0.0,\"g\":4,\"x\":{i}.0,\"z\":0.0}}");
        sb.Append("]},\"ideal\":");
        if (!ideal) sb.Append("null");
        else
        {
            sb.Append("{\"version\":1,\"trust\":\"good\",\"ideal_lap\":").Append(idealLap.ToString(CultureInfo.InvariantCulture))
              .Append(",\"driven_lap\":139.3,\"reference_lap\":139.7,\"level\":1.02,\"track_length\":6000.0,\"corners\":[],\"points\":[");
            for (int i = 0; i < points; i++) sb.Append(i > 0 ? "," : "").Append($"{{\"dist\":{50 + 100 * i},\"speed\":160.0}}");
            sb.Append("]}");
        }
        // The lap of every driver's fastest corners (combined_lap.py): 6000 m at 156.07 km/h is 138.4 s
        sb.Append(",\"combined\":");
        if (!combined) sb.Append("null");
        else
        {
            sb.Append("{\"version\":1,\"trust\":\"good\",\"combined_lap\":138.4,\"best_lap\":139.1,\"gain\":0.7,\"drivers\":3,\"drivers_used\":2,\"laps\":40,")
              .Append("\"track_length\":6000.0,\"pieces\":[{\"from\":380,\"to\":2980,\"time\":60.2,\"join\":0.0,\"driver\":1},")
              .Append("{\"from\":2980,\"to\":380,\"time\":78.2,\"join\":0.0,\"driver\":2}],\"points\":[");
            for (int i = 0; i < points; i++) sb.Append(i > 0 ? "," : "").Append($"{{\"dist\":{50 + 100 * i},\"speed\":156.07}}");
            sb.Append("]}");
        }
        return JsonDocument.Parse(sb.Append('}').ToString()).RootElement.Clone();
    }

    Check("an answer with a lap is kept", ReferenceFiles.Store(folder, Answer("GT3")));
    var store = new ReferenceLapStore(folder);
    var info = store.Find("sim", "SPA", "gp", "gt3");
    Check("the app's own reader finds it in the index", info is { File: "Sim/Spa/GP/GT3.json", Drivers: 3, Laps: 40 } && store.Available, $"{info}");
    if (info != null)
    {
        using var lap = store.Load(info);
        Check("and reads the lap", lap != null && RivalLap.Samples(lap.Points, info.LapTime, 6000f) is { Count: 60 });
        Check("and the lap the car's limits allow, on the game's own clock", store.LoadIdeal(info) is { Good: true, Points: 60 } car
            && Math.Abs(car.LapTime - 135.8f * 139.7f / 139.3f) < 0.01f);
        Check("and the lap of every driver's fastest corners", store.LoadCombined(info) is { Good: true, Drivers: 3, DriversUsed: 2, Points: 60 } field
            && Math.Abs(field.LapTime - 138.4f) < 0.01f && field.Pieces.Count == 2 && Math.Abs(field.TimeBetween(0f, 0f) - 138.4f) < 0.05f);
        Check("a lap just kept is fresh, a day later it is not", ReferenceFiles.Fresh(folder, info.File, DateTime.UtcNow)
            && !ReferenceFiles.Fresh(folder, info.File, DateTime.UtcNow.AddHours(21)));
    }
    Check("another car is added to the index", ReferenceFiles.Store(folder, Answer("Cup")) && store.All().Count == 2);
    Check("the same car again replaces its own line", ReferenceFiles.Store(folder, Answer("GT3", idealLap: 135.1)) && store.All().Count == 2
        && store.LoadIdeal(store.Find("Sim", "Spa", "GP", "GT3")!) is { } newer && Math.Abs(newer.LapTime - 135.1f * 139.7f / 139.3f) < 0.01f);
    Check("a night that has no ideal lap any more takes the old one away", ReferenceFiles.Store(folder, Answer("GT3", ideal: false))
        && store.LoadIdeal(store.Find("Sim", "Spa", "GP", "GT3")!) == null && store.Find("Sim", "Spa", "GP", "GT3") != null);
    Check("the lap of the fastest corners stayed, and goes when a night has none any more",
        store.LoadCombined(store.Find("Sim", "Spa", "GP", "GT3")!) != null && ReferenceFiles.Store(folder, Answer("GT3", combined: false))
        && store.LoadCombined(store.Find("Sim", "Spa", "GP", "GT3")!) == null && store.Find("Sim", "Spa", "GP", "GT3") != null);
    int before =Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length;
    Check("a lap of too few points is not kept", !ReferenceFiles.Store(folder, Answer("Kart", points: 20)));
    foreach (var name in new[] { "../../outside.json", "C:/outside.json", "Sim/Spa/GP/GT3.exe", "" })
        Check($"an answer naming '{name}' writes nothing", !ReferenceFiles.Store(folder, Answer("Evil", file: name)));
    Check("nothing was written by the refused answers", Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length == before
        && !File.Exists(Path.Combine(root, "outside.json")));
    Check("an answer that is no answer is refused", !ReferenceFiles.Store(folder, JsonDocument.Parse("{\"success\":true,\"no_data\":true}").RootElement)
        && !ReferenceFiles.Store(folder, JsonDocument.Parse("[]").RootElement));
    File.WriteAllText(Path.Combine(folder, "laps", "index.json"), "not json at all");
    Check("an index that does not read is started again", ReferenceFiles.Store(folder, Answer("GT3")) && new ReferenceLapStore(folder).All().Count == 1);

    // ── What every car holds ──
    string limits = "{\"version\":1,\"generated\":\"2099-01-01T00:00:00Z\",\"cars\":[{\"game\":\"Sim\",\"car\":\"GT3\",\"sessions\":20,\"drivers\":6,\"confidence\":\"high\"," +
                    "\"lat\":{\"a0\":15.0,\"k\":0.0,\"table\":[[50,15.0],[100,15.0],[150,15.0],[200,15.0]]}}]}";
    Check("car limits are due when there are none", ReferenceFiles.CarLimitsDue(Path.Combine(root, "empty"), DateTime.UtcNow));
    Check("a car-limits file is kept", ReferenceFiles.StoreCarLimits(folder, limits) && !ReferenceFiles.CarLimitsDue(folder, DateTime.UtcNow)
        && ReferenceFiles.CarLimitsDue(folder, DateTime.UtcNow.AddHours(21)));
    Check("what is no car-limits file is not", !ReferenceFiles.StoreCarLimits(folder, "{\"cars\":[]}") && !ReferenceFiles.StoreCarLimits(folder, "{\"cars\":[")
        && !ReferenceFiles.StoreCarLimits(folder, "[1,2,3,4,5,6,7,8,9,10]") && File.ReadAllText(Path.Combine(folder, "car-limits.json")) == limits);

    // ── A folder that is a link (the owner's PC: a junction into the archive) is never written ──
    string target = Path.Combine(root, "archive-reference"), link = Path.Combine(root, "LinkedReference");
    Directory.CreateDirectory(target);
    bool linked = false;
    try { Directory.CreateSymbolicLink(link, target); linked = true; }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
    {
        if (OperatingSystem.IsWindows())
        {
            // A junction needs no privilege, as on the owner's PC
            using var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
            made?.WaitForExit(10000);
            linked = Directory.Exists(link);
        }
    }
    if (!linked) Console.WriteLine("SKIP a linked folder could not be made here; the check of it is left out");
    else
    {
        Check("a folder that is a link is seen as one", ReferenceFiles.IsLinked(link) && !ReferenceFiles.IsLinked(folder) && !ReferenceFiles.IsLinked(Path.Combine(root, "not there")));
        Check("and nothing is written into it", !ReferenceFiles.Store(link, Answer("GT3")) && !ReferenceFiles.StoreCarLimits(link, limits)
            && Directory.GetFileSystemEntries(target).Length == 0);
    }

    // ── When the server is asked ──
    var wire = new NightServer(car => Answer(car));
    using var api = new PitCrewApiClient(wire) { BaseUrl = "http://pitcrew.test" };
    string own = Path.Combine(root, "PlayerReference");
    var player = new ReferenceLapStore(own);
    Check("without a login nothing is asked", !await player.SyncAsync(api, "Sim", "Spa", "GP", "GT3") && wire.LapRequests == 0);
    await api.LoginAsync("Fixture", "synthetic");
    Check("a player without the lap gets it from the server", await player.SyncAsync(api, "Sim", "Spa", "GP", "GT3") && wire.LapRequests == 1
        && player.Find("Sim", "Spa", "GP", "GT3") is { } got && player.LoadIdeal(got) is { Good: true });
    Check("the request names the car and the track", wire.LastQuery.Contains("track=Spa") && wire.LastQuery.Contains("car=GT3") && wire.LastQuery.Contains("variation=GP"), wire.LastQuery);
    Check("a lap that is fresh is not asked for again", !await player.SyncAsync(api, "Sim", "Spa", "GP", "GT3") && wire.LapRequests == 1);
    Check("a car the night has no lap for is asked once, not every session", !await player.SyncAsync(api, "Sim", "Spa", "GP", "Unknown")
        && !await player.SyncAsync(api, "Sim", "Spa", "GP", "Unknown") && wire.LapRequests == 2);
    Check("a server that does not know the route changes nothing", !await new ReferenceLapStore(Path.Combine(root, "Old")).SyncAsync(
        new PitCrewApiClientWith(new NightServer(car => Answer(car)) { Old = true }, api).Client, "Sim", "Spa", "GP", "GT3") && !Directory.Exists(Path.Combine(root, "Old", "laps")));
    if (linked)
    {
        var owner = new ReferenceLapStore(link);
        int asked = wire.LapRequests + wire.LimitRequests;
        Check("the owner's own PC never asks: its folder is the archive", !await owner.SyncAsync(api, "Sim", "Spa", "GP", "GT3")
            && !await owner.SyncCarLimitsAsync(api) && wire.LapRequests + wire.LimitRequests == asked);
    }
    wire.Limits = limits;
    Check("what every car holds is fetched when there is none here", await player.SyncCarLimitsAsync(api) && wire.LimitRequests == 1
        && File.Exists(Path.Combine(own, "car-limits.json")));
    Check("and not again while it is fresh", !await player.SyncCarLimitsAsync(api) && wire.LimitRequests == 1);
    CarLimits.UseFile(Path.Combine(own, "car-limits.json"));
    Check("the coaches read the fetched set", CarLimits.Find("Sim", "GT3", "") is { Confidence: LimitConfidence.High } && CarLimits.Generated.StartsWith("2099"), CarLimits.Generated);
    CarLimits.UseFile(null);

    // Where each game takes the lap, all layouts in one file (/api/reference/track-limits, 4 December 2026)
    Check("track limits are not fetched while the server has none", !await player.SyncTrackLimitsAsync(api) && wire.TrackRequests == 1
        && !Directory.Exists(Path.Combine(own, "track-limits")));
    var trackPlayer = new ReferenceLapStore(Path.Combine(root, "TrackPlayer"));
    wire.TrackLimits = "{\"version\":1,\"layouts\":["
        + "{\"game\":\"Sim\",\"track\":\"Spa\",\"variation\":\"GP\",\"file\":\"Sim/Spa/GP.json\",\"data\":{\"version\":1,\"game\":\"Sim\",\"track\":\"Spa\","
        + "\"variation\":\"GP\",\"track_length\":7004.0,\"drivers\":3,\"laps_judged\":40,\"verdict_known\":true,\"lost\":3,"
        + "\"lost_at\":[[512.5,1],[530.0,2],[6100.0,3]],\"wheels_from\":\"wheel count\",\"four_off\":{\"kept\":5,\"lost\":20}}},"
        + "{\"game\":\"Sim\",\"track\":\"Sly\",\"variation\":\"\",\"file\":\"../../escape.json\",\"data\":{\"version\":1}},"
        + "{\"game\":\"Sim\",\"track\":\"Empty\",\"variation\":\"\",\"file\":\"Sim/Empty.json\"}]}";
    Check("track limits are fetched and written where the coaches read them", await trackPlayer.SyncTrackLimitsAsync(api) && wire.TrackRequests == 2
        && trackPlayer.LoadTrackVerdicts("sim", "SPA", "gp") is { Lost: 3, Laps: 40, FourLost: 20, Drivers: 3 });
    Check("a layout naming a file outside the folder, or without data, is left out",
        !File.Exists(Path.Combine(root, "escape.json")) && !File.Exists(Path.Combine(root, "TrackPlayer", "track-limits", "Sim", "Empty.json"))
        && trackPlayer.LoadTrackVerdicts("Sim", "Sly", "") == null);
    Check("and not asked again while they are fresh", !await trackPlayer.SyncTrackLimitsAsync(api) && wire.TrackRequests == 2);
    Check("an answer that is no track-limits file writes nothing", !ReferenceFiles.StoreTrackLimits(Path.Combine(root, "Nothing"), "{\"layouts\":[1,2,3,4,5]}")
        && !ReferenceFiles.StoreTrackLimits(Path.Combine(root, "Nothing"), "{\"layouts\":[") && !Directory.Exists(Path.Combine(root, "Nothing")));
    // The real file of the publish step (Server/tools/archive/track_limits_public.py), when one is named
    if (Environment.GetEnvironmentVariable("PITCREW_TRACK_LIMITS_FILE") is { Length: > 0 } realFile && File.Exists(realFile))
    {
        string realFolder = Path.Combine(root, "RealTrackLimits");
        using var real = JsonDocument.Parse(File.ReadAllText(realFile));
        var all = real.RootElement.GetProperty("layouts").EnumerateArray().ToList();
        bool kept = ReferenceFiles.StoreTrackLimits(realFolder, File.ReadAllText(realFile));
        var realStore = new ReferenceLapStore(realFolder);
        int read = all.Count(l => realStore.LoadTrackVerdicts(l.GetProperty("game").GetString()!, l.GetProperty("track").GetString()!,
            l.GetProperty("variation").GetString()!) != null);
        Check("every layout of the real file reads back through the coaches' reader", kept && read == all.Count, $"{read} of {all.Count}");
    }
    if (linked)
        Check("the owner's PC never fetches track limits: its folder is the archive", !await new ReferenceLapStore(link).SyncTrackLimitsAsync(api)
            && wire.TrackRequests == 2 && !ReferenceFiles.StoreTrackLimits(link, wire.TrackLimits));
}
finally
{
    try { Directory.Delete(root, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
}
Console.WriteLine(failed == 0 ? $"{checks} passed, 0 failed" : $"{checks - failed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

/// <summary>A second client on another server with the login of the first (the token is all a request carries).</summary>
sealed class PitCrewApiClientWith
{
    public PitCrewApiClient Client { get; }
    public PitCrewApiClientWith(HttpMessageHandler server, PitCrewApiClient loggedIn)
    {
        Client = new PitCrewApiClient(server) { BaseUrl = "http://pitcrew.test" };
        Client.LoginAsync("Fixture", "synthetic").GetAwaiter().GetResult();
    }
}

/// <summary>The server's two routes of routes/reference_routes.py, as far as the app sees them.</summary>
sealed class NightServer(Func<string, JsonElement> answer) : HttpMessageHandler
{
    public int LapRequests, LimitRequests, TrackRequests;
    public string LastQuery = "";
    public string? Limits, TrackLimits;
    public bool Old;      // a server from before 12 November 2026: the routes do not exist

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        string path = request.RequestUri!.AbsolutePath;
        HttpResponseMessage Json(string text, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        if (path == "/api/login") return Task.FromResult(Json("{\"token\":\"synthetic\",\"username\":\"Fixture\",\"user_id\":1}"));
        if (Old) return Task.FromResult(Json("{\"error\":\"not found\"}", HttpStatusCode.NotFound));
        if (path == "/api/reference/lap")
        {
            LapRequests++;
            LastQuery = Uri.UnescapeDataString(request.RequestUri.Query);
            if (request.Headers.Authorization == null) return Task.FromResult(Json("{\"error\":\"token\"}", HttpStatusCode.Unauthorized));
            return Task.FromResult(LastQuery.Contains("car=GT3")
                ? Json(answer("GT3").GetRawText())
                : Json("{\"success\":true,\"no_data\":true}"));
        }
        if (path == "/api/reference/car-limits")
        {
            LimitRequests++;
            return Task.FromResult(Limits == null ? Json("{\"success\":false}", HttpStatusCode.NotFound) : Json(Limits));
        }
        if (path == "/api/reference/track-limits")
        {
            TrackRequests++;
            return Task.FromResult(TrackLimits == null ? Json("{\"success\":false}", HttpStatusCode.NotFound) : Json(TrackLimits));
        }
        return Task.FromResult(Json("{\"success\":true}"));
    }
}
