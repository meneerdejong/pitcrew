// The AI coaches' tools (CoachTools) on real sessions from the local database, read-only (LocalTelemetryStore.OpenForReading):
// what each tool gives the model, how long it takes, how big it is, and whether the numbers add up.
//
//   CoachToolsTest <session-id>                                  every tool for that session, with the checks
//   CoachToolsTest <session-id> --tool lap_compare --args "{\"lap\":5}"   one tool, its full JSON
//   CoachToolsTest --eval                                        the checks over every session in tools/eval/sessions.txt
//   CoachToolsTest <session-id> --ask "Where do I lose time?" [--persona Jack] [--lang nl]
//                 a real conversation with the AI provider saved in PitCrew's AI tab (costs that provider's tokens):
//                 the tools the model called, and its answer
//   --db <path>   another database (default: the owner's)    --full   whole JSON instead of the first 1200 characters
//   --quiet       checks only                                --settings <path>   another ai_settings.json
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Ai;
using PitCrewSharp.Services.Localization;

Environment.SetEnvironmentVariable(AppLog.FolderVariable, Path.Combine(Path.GetTempPath(), "pitcrew-coach-tools-test-logs"));
LocalizationService.Instance.SetLanguage("en");

string? Arg(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

string db = Arg("--db") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "PitCrew", "Users", "André de Jong", "Data", "telemetry.db");
bool quiet = args.Contains("--quiet");
bool full = args.Contains("--full");
const int MaxResultChars = 8000;   // about 2,000 tokens: a tool result should stay well under that

var store = LocalTelemetryStore.OpenForReading(db);
int passed = 0, failed = 0;

void Check(string name, bool ok, string? detail = null)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}" + (!ok && detail != null ? $"\n        {detail}" : ""));
}

void Info(string text) => Console.WriteLine($"  info  {text}");

if (args.Contains("--eval"))
{
    var list = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "eval", "sessions.txt");
    var ids = File.ReadAllLines(list)
        .Select(l => l.Split('#')[0].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())
        .Where(s => int.TryParse(s, out _)).Select(int.Parse).Distinct().ToList();
    foreach (var id in ids) RunSession(id, true);
}
else if (args.Length > 0 && int.TryParse(args[0], out int sessionId))
{
    if (Arg("--tool") is { } tool)
    {
        var tools = new CoachTools(store) { SessionId = sessionId };
        var watch = Stopwatch.StartNew();
        var json = tools.Run(tool, Arg("--args") ?? "{}", withNames: args.Contains("--names"));
        Console.WriteLine($"{tool}: {watch.ElapsedMilliseconds} ms, {json.Length} chars\n{Pretty(json)}");
        return 0;
    }
    if (Arg("--ask") is { } question)
    {
        // The AI settings sit next to the Data folder, as the app keeps them (MainWindow: <user folder>\ai_settings.json)
        string settings = Arg("--settings") ?? Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(db)!)!, "ai_settings.json");
        var ai = new AiChatService();
        if (!await ai.LoadSettingsAsync(settings) || !ai.IsConfigured)
        {
            Console.WriteLine($"no AI provider set up in {settings} (PitCrew's AI tab)");
            return 2;
        }
        string persona = Arg("--persona") ?? "Jack";
        var coachTools = new CoachTools(store) { SessionId = sessionId };
        var watch = Stopwatch.StartNew();
        var reply = await ai.ChatWithToolsAsync(persona, question, coachTools.For(persona), lang: Arg("--lang") ?? "en");
        foreach (var call in reply.Calls)
            Console.WriteLine($"  tool {call.Name}({call.Arguments}) {call.Milliseconds} ms, {call.Result.Length} chars"
                + (call.Failed ? $", failed: {call.Result}" : ""));
        if (reply.Unbacked.Count > 0) Console.WriteLine($"  number guard: left out sentences with {string.Join(", ", reply.Unbacked)}");
        Console.WriteLine($"\n{persona} ({ai.Provider} · {ai.Model}, {reply.Rounds} rounds, {watch.Elapsed.TotalSeconds:0.0} s):\n{reply.Text}");
        return reply.Failed ? 1 : 0;
    }
    RunSession(sessionId, quiet);
}
else
{
    Console.WriteLine("usage: CoachToolsTest <session-id> [--tool name --args json] [--full] [--quiet] | --eval   [--db path]");
    return 2;
}

Console.WriteLine($"\n{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;


void RunSession(int sid, bool checksOnly)
{
    var tools = new CoachTools(store) { SessionId = sid };
    var (track, lapNumbers, bestValid) = FromDatabase(sid);
    Console.WriteLine($"\n== Session {sid}: {track}, {lapNumbers.Count} timed laps");

    var given = new List<string>();   // every tool result of the session, for the number guard check at the end

    string Call(string name, string arguments = "{}")
    {
        var watch = Stopwatch.StartNew();
        var json = tools.Run(name, arguments);
        given.Add(json);
        bool error = json.StartsWith("{\"error\":");
        Console.WriteLine($"  -- {name}({(arguments == "{}" ? "" : arguments)}): {watch.ElapsedMilliseconds} ms, {json.Length} chars{(error ? ", " + json : "")}");
        if (!checksOnly && !error) Console.WriteLine(Indent(full ? Pretty(json) : Clip(Pretty(json), 1200)));
        Check($"{name}: valid JSON under {MaxResultChars / 1000} KB", IsJson(json) && json.Length <= MaxResultChars, $"{json.Length} chars");
        return json;
    }

    using var overview = Parse(Call("session_overview"));
    Check("session_overview: no error, same track and lap count as the database",
        !overview.RootElement.TryGetProperty("error", out _)
        && overview.RootElement.GetProperty("track").GetString() == track
        && overview.RootElement.GetProperty("laps").GetInt32() == lapNumbers.Count, overview.RootElement.GetRawText());

    using var laps = Parse(Call("lap_list"));
    var lapArray = laps.RootElement.GetProperty("laps");
    Check("lap_list: every lap (up to 40), best lap = fastest valid in the database",
        lapArray.GetArrayLength() == Math.Min(40, lapNumbers.Count)
        && (bestValid == null || Math.Abs(laps.RootElement.GetProperty("best_lap_s").GetDouble() - bestValid.Value) < 0.0015),
        $"{lapArray.GetArrayLength()} laps, best {laps.RootElement.GetProperty("best_lap_s")}, database {bestValid}");

    var pitLaps = lapArray.EnumerateArray().Where(l => l.TryGetProperty("pit_lane", out _)).Select(l => l.GetProperty("lap").GetInt32()).ToList();
    if (pitLaps.Count > 0) Info($"laps through the pit lane: {string.Join(", ", pitLaps)}");

    // lap_compare: the slowest valid laps (not through the pit lane) against the best, until one still has its recording (older sessions keep only
    // the fastest lap's telemetry)
    var candidates = lapArray.EnumerateArray()
        .Where(l => l.GetProperty("valid").GetBoolean() && !l.TryGetProperty("pit_lane", out _)
                    && l.TryGetProperty("to_best_s", out var d) && d.GetDouble() > 0.05)
        .OrderByDescending(l => l.GetProperty("to_best_s").GetDouble())
        .Select(l => l.GetProperty("lap").GetInt32()).Take(6).ToList();
    bool compared = false;
    foreach (var lap in candidates)
    {
        using var compare = Parse(Call("lap_compare", $"{{\"lap\":{lap}}}"));
        var root = compare.RootElement;
        if (!root.TryGetProperty("corners", out var stretches)) { Info($"lap {lap}: {root.GetProperty("corner_detail_missing").GetString()}"); continue; }
        double sum = stretches.EnumerateArray().Sum(c => c.GetProperty("delta_s").GetDouble());
        double delta = root.GetProperty("delta_s").GetDouble();
        // Each corner's delta is rounded to 0.01 s, so the sum may drift by half a hundredth per corner
        double tolerance = 0.006 * stretches.GetArrayLength() + 0.002;
        Check($"lap_compare lap {lap}: the corner deltas add up to the lap delta ({delta:+0.000;-0.000} s)", Math.Abs(sum - delta) <= tolerance,
            $"sum {sum:0.000} vs {delta:0.000} over {stretches.GetArrayLength()} stretches");
        var worst = stretches.EnumerateArray().OrderByDescending(c => c.GetProperty("delta_s").GetDouble()).Take(3)
            .Select(c => $"{(c.TryGetProperty("corner", out var n) ? "T" + n : "line")} {c.GetProperty("delta_s").GetDouble():+0.00;-0.00}");
        Info($"lap {lap} lost most in: {string.Join(", ", worst)}");
        compared = true;
        break;
    }
    if (!compared) Info("no slower valid lap with its recording kept: lap_compare per corner not checked");

    using var corners = Parse(Call("corner_stats"));
    if (corners.RootElement.TryGetProperty("error", out var cornerError)) Info($"corner_stats: {cornerError.GetString()}");
    else
    {
        var list = corners.RootElement.GetProperty("corners").EnumerateArray().ToList();
        Check("corner_stats: corners listed, distinct numbers, no negative time lost", list.Count > 0
            && list.Select(c => c.GetProperty("corner").GetInt32()).Distinct().Count() == list.Count
            && list.All(c => !c.TryGetProperty("time_lost_s", out var t) || t.GetDouble() >= 0), corners.RootElement.GetRawText());
        var worst = list.FirstOrDefault(c => c.TryGetProperty("time_lost_s", out _));
        if (worst.ValueKind == JsonValueKind.Object)
        {
            int number = worst.GetProperty("corner").GetInt32();
            using var detail = Parse(Call("corner_stats", $"{{\"corner\":{number}}}"));
            var corner = detail.RootElement.GetProperty("corner");
            Check($"corner_stats T{number}: best and typical pass, typical not faster than best",
                corner.TryGetProperty("best_pass", out _) && corner.TryGetProperty("typical_pass", out _)
                && corner.GetProperty("typical_s").GetDouble() >= corner.GetProperty("best_s").GetDouble(), corner.GetRawText());
            Call("track_guide", $"{{\"corner\":{number}}}");
            // Jack's plan for the next session, checked against this track's real map (nothing is saved here)
            var planned = tools.Run("plan_next_session", $"{{\"corner\":{number},\"aspect\":\"minimum_speed\"}}");
            var refused = tools.Run("plan_next_session", "{\"corner\":999,\"aspect\":\"line\"}");
            Check($"plan_next_session: T{number} planned, corner 999 refused", planned.Contains("\"planned\"") && refused.Contains("no corner 999")
                && CoachTools.PlannedFocus(new[] { new AiToolCall("plan_next_session", "{}", planned, 1, false) }).FirstOrDefault()?.Corner == number,
                planned + " / " + refused);
        }
    }

    foreach (var name in new[] { "track_guide", "fuel_plan", "tyres_brakes", "setup_advice", "race_state", "coach_log", "coach_memory", "driver_profile" })
    {
        using var result = Parse(Call(name));
        if (result.RootElement.TryGetProperty("error", out var error)) Info($"{name}: {error.GetString()}");
    }

    // The write-up's corner section and Jack's corner_stats tool: the same corners, the same time lost
    var analysis = new PostSessionAnalyzer(store).AnalyzeSession(sid);
    if (corners.RootElement.TryGetProperty("corners", out var toolCorners))
    {
        var fromTool = toolCorners.EnumerateArray().Where(c => c.TryGetProperty("time_lost_s", out _))
            .Select(c => (Corner: c.GetProperty("corner").GetInt32(), Lost: c.GetProperty("time_lost_s").GetDouble())).Take(5).ToList();
        var fromWriteUp = analysis.CornerAnalysis?.WorstCorners.Select(c => (Corner: c.CornerNumber, Lost: Math.Round(c.TimeLoss, 2))).ToList() ?? new();
        Check("write-up corners = Jack's corner_stats: the same worst corners and time lost",
            fromTool.Count == fromWriteUp.Count && fromTool.Zip(fromWriteUp).All(x => x.First.Corner == x.Second.Corner && Math.Abs(x.First.Lost - x.Second.Lost) < 0.006),
            $"tool {string.Join(" ", fromTool.Select(x => $"T{x.Corner}:{x.Lost}"))} / write-up {string.Join(" ", fromWriteUp.Select(x => $"T{x.Corner}:{x.Lost}"))}");
    }
    else Check("no corner map: no corner section in the write-up", analysis.CornerAnalysis == null);

    // The fastest corners of the session as one lap (CombinedLap): never slower than the best lap, the gain is the
    // difference, and the write-up shows the same lap (or none, when a piece was passed only once or nothing is gained)
    if (corners.RootElement.TryGetProperty("best_corners_together", out var together) && together.ValueKind == JsonValueKind.Object)
    {
        double lapS = together.GetProperty("lap_s").GetDouble(), bestS = together.GetProperty("best_lap_s").GetDouble();
        double gainS = together.GetProperty("gain_s").GetDouble();
        Check("best corners together: not slower than the best lap, and the gain is the difference",
            lapS <= bestS + 0.0005 && Math.Abs(bestS - lapS - gainS) < 0.002, together.GetRawText());
        float written = analysis.CornerAnalysis?.CombinedLapTime ?? 0f;
        Check("the write-up shows the same lap of the best corners, or none", written == 0f || Math.Abs(written - lapS) < 0.002, $"{written} / {lapS}");
    }

    // The number guard on this session's real tool results: what a coach would say from them, rounded the way people
    // round and in Dutch with decimal commas, is backed; numbers that aren't there are caught
    var guard = new NumberGuard(given);
    var best = laps.RootElement.GetProperty("best_lap_s").GetDouble();
    string LapTime(double s, string format) => $"{(int)(s / 60)}:{(s % 60).ToString(format, CultureInfo.InvariantCulture)}";
    var spoken = new List<string>
    {
        $"Your best lap was {LapTime(best, "00.000")}, call it {LapTime(best, "00.0")}.",
        $"Je beste ronde was {LapTime(best, "00.0").Replace('.', ',')}, dat is {Math.Round(best, 1).ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',')} seconden.",
    };
    if (corners.RootElement.TryGetProperty("corners", out var cornerList) && cornerList.EnumerateArray().FirstOrDefault(c => c.TryGetProperty("time_lost_s", out _)) is { ValueKind: JsonValueKind.Object } worstCorner)
        spoken.Add($"Turn {worstCorner.GetProperty("corner").GetInt32()} costs you {worstCorner.GetProperty("time_lost_s").GetDouble().ToString("0.0#", CultureInfo.InvariantCulture)} s against your best pass.");
    var backed = spoken.Where(s => guard.Unbacked(s).Count > 0).ToList();
    Check("number guard: what the tools said, rounded or with decimal commas, is backed", backed.Count == 0,
        string.Join(" / ", backed.Select(s => $"{s} -> {string.Join(",", guard.Unbacked(s))}")));
    var invented = guard.Unbacked("Aim for 1234.5 litres and 9876 rpm.");
    Check("number guard: invented numbers are caught", invented.Count == 2, string.Join(",", invented));
}

(string Track, List<int> LapNumbers, double? BestValid) FromDatabase(int sid)
{
    using var conn = store.CreateReadConnection();
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT track FROM sessions WHERE id = $s";
    cmd.Parameters.AddWithValue("$s", sid);
    var track = cmd.ExecuteScalar() as string ?? "?";
    // Every lap in driving order; a lap saved twice in a row counts once (two runs in one session keep both, as in CoachTools)
    cmd.CommandText = "SELECT lap_number, lap_time, IFNULL(valid, 1) FROM lap_times WHERE session_id = $s AND lap_time > 0 ORDER BY id";
    var rows = new List<(int Lap, double Time, bool Valid)>();
    using (var r = cmd.ExecuteReader())
        while (r.Read())
        {
            var row = (r.GetInt32(0), r.GetDouble(1), r.GetInt32(2) != 0);
            if (rows.Count > 0 && rows[^1].Lap == row.Item1) rows[^1] = row; else rows.Add(row);
        }
    var laps = rows.Select(l => l.Lap).ToList();
    var valid = rows.Where(l => l.Valid).ToList();
    return (track, laps, valid.Count > 0 ? valid.Min(l => l.Time) : null);
}

static JsonDocument Parse(string json) => JsonDocument.Parse(json);

static bool IsJson(string json)
{
    try { using var _ = JsonDocument.Parse(json); return true; }
    catch (JsonException) { return false; }
}

static string Pretty(string json)
{
    using var doc = JsonDocument.Parse(json);
    return JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}

static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + "\n      …";

static string Indent(string text) => string.Join("\n", text.Split('\n').Select(l => "      " + l));
