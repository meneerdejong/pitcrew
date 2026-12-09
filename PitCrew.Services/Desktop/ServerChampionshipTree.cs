using System.Globalization;
using System.Text.Json;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

public enum ServerChampKind { Season, Feed, Round, Lap, Note }

public enum ServerChampTone { Normal, Muted, Yellow, Teal, Purple }

/// <summary>One branch of the tree. Rounds that were raced and seasons fill their children when they open, as in Windows' MainWindow.Betting.</summary>
public sealed record ServerChampNode(ServerChampKind Kind, string Header, ServerChampTone Tone, bool Bold, int SeasonId, int Round = 0, bool Raced = false, string Track = "")
{
    public bool Opens => Kind == ServerChampKind.Season || Kind == ServerChampKind.Round && Raced;
}

public sealed record ServerChampLine(string Text, ServerChampTone Tone, double Size = 11, bool Bold = false, bool Wrap = false);

public sealed record ServerChampDriver(string Name, string Reference);

/// <summary>What the right side shows for the selected branch; Drivers is set for the season story only.</summary>
public sealed record ServerChampDetail(string Title, IReadOnlyList<ServerChampLine> Lines, IReadOnlyList<ServerChampDriver>? Drivers = null);

/// <summary>
/// The server's championships as a tree: season, its rounds, their lap times. Only the first level loads up front; a season has ten
/// rounds and each round a dozen laps, and most of that stays closed. Reads through <paramref name="get"/> so the owner decides which
/// profile asks.
/// </summary>
public sealed class ServerChampionshipTree(Func<string, Task<JsonElement?>> get)
{
    private const string Seasons = "/api/championship/seasons";

    public async Task<(IReadOnlyList<ServerChampNode> Seasons, string? Message)> LoadSeasonsAsync()
    {
        var body = await get(Seasons);
        if (Items(body, "seasons") is not { } seasons) return ([], L.Get("ui.bet.champs_failed"));
        var nodes = new List<ServerChampNode>();
        foreach (var season in seasons)
        {
            var id = Int(season, "id");
            if (id <= 0) continue;
            var total = Int(season, "total_rounds");
            var current = Int(season, "current_round");
            var progress = total > 0 ? L.Get("ui.bet.round_of", current, total) : L.Get("ui.bet.round_n", current);
            nodes.Add(new ServerChampNode(ServerChampKind.Season, $"\U0001F3C6  {Str(season, "name", L.Get("ui.bet.championship"))}   ({progress})", ServerChampTone.Yellow, true, id));
        }
        return (nodes, nodes.Count == 0 ? L.Get("ui.bet.none_yet") : null);
    }

    /// <summary>The results come from the server; circuits of rounds still to come exist only in the calendar of this PC, and only if this is its own season.</summary>
    public async Task<IReadOnlyList<ServerChampNode>> LoadSeasonAsync(ServerChampNode node, SeasonState? local)
    {
        var detail = await get($"{Seasons}/{node.SeasonId}");
        var season = detail is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("season", out var s) ? s : default;
        var results = Items(await get($"{Seasons}/{node.SeasonId}/rounds"), "results") ?? [];
        var byRound = results.GroupBy(x => Int(x, "round_number")).ToDictionary(g => g.Key, g => g.ToList());
        var ours = local != null && local.Calendar.Count > 0 && Str(season, "external_ref") == local.SeasonId;
        var planned = ours ? local!.Calendar.GroupBy(x => x.RoundNumber).ToDictionary(g => g.Key, g => g.First()) : [];
        var total = Int(season, "total_rounds");
        if (total <= 0) total = Math.Max(planned.Count, byRound.Keys.DefaultIfEmpty(0).Max());

        var nodes = new List<ServerChampNode> { new(ServerChampKind.Feed, "\U0001F4F0  " + L.Get("ui.bet.season_story"), ServerChampTone.Teal, false, node.SeasonId) };
        for (var round = 1; round <= total; round++)
        {
            byRound.TryGetValue(round, out var finished);
            planned.TryGetValue(round, out var plan);
            var circuit = finished?.Select(x => Str(x, "track")).FirstOrDefault(x => x.Length > 0)
                ?? (plan != null && !string.IsNullOrWhiteSpace(plan.TrackKey) ? plan.TrackDisplay : "");
            if (finished is { Count: > 0 })
            {
                var name = Str(finished.OrderBy(x => Int(x, "finish_position", int.MaxValue)).First(), "name");
                var head = $"R{round}  {Trim(circuit.Length > 0 ? circuit : L.Get("ui.bet.unknown_circuit"), 22)}" + (name.Length > 0 ? $"  ✓ {Trim(name, 18)}" : "  ✓");
                nodes.Add(new ServerChampNode(ServerChampKind.Round, head, ServerChampTone.Normal, false, node.SeasonId, round, true, circuit));
            }
            else
            {
                var head = $"R{round}  {Trim(circuit.Length > 0 ? circuit : L.Get("ui.bet.not_planned"), 22)}" + L.Get("ui.bet.still_to_drive");
                nodes.Add(new ServerChampNode(ServerChampKind.Round, head, ServerChampTone.Muted, false, node.SeasonId, round, false, circuit));
            }
        }
        return nodes;
    }

    public async Task<IReadOnlyList<ServerChampNode>> LoadLapsAsync(ServerChampNode node)
    {
        var body = await get($"{Seasons}/{node.SeasonId}/rounds/{node.Round}/laps");
        var laps = Items(body, "laps") ?? [];
        if (laps.Count == 0)
            return [new ServerChampNode(ServerChampKind.Note, body is { } reason ? Str(reason, "reason", L.Get("ui.bet.no_laps_stored")) : L.Get("ui.bet.no_answer"), ServerChampTone.Muted, false, node.SeasonId)];
        var best = laps.Select(x => Dec(x, "lap_time")).Where(x => x > 0).DefaultIfEmpty(0m).Min();
        return laps.Select(lap =>
        {
            var number = Int(lap, "lap_number");
            var time = Dec(lap, "lap_time");
            var valid = Str(lap, "valid") is not ("nee" or "0");
            var isBest = time > 0 && time == best;
            var head = $"{L.Get("ui.bet.lap_n", number),-10}{LapTime(time),10}" + (isBest ? "  ★" : valid ? "" : "  " + L.Get("ui.bet.invalid_lap"));
            return new ServerChampNode(ServerChampKind.Lap, head, isBest ? ServerChampTone.Purple : valid ? ServerChampTone.Normal : ServerChampTone.Muted, false, node.SeasonId, node.Round, true);
        }).ToList();
    }

    public async Task<ServerChampDetail?> LoadDetailAsync(ServerChampNode node, string? driverRef = null) => node.Kind switch
    {
        ServerChampKind.Season => await StandingsAsync(node.SeasonId),
        ServerChampKind.Feed => await FeedAsync(node.SeasonId, driverRef),
        ServerChampKind.Round or ServerChampKind.Lap => await RoundAsync(node),
        _ => null
    };

    private async Task<(JsonElement Season, List<JsonElement> Standings)?> SeasonAsync(int id)
    {
        var body = await get($"{Seasons}/{id}");
        if (Items(body, "standings") is not { } standings) return null;
        return (body!.Value.TryGetProperty("season", out var season) ? season : default, standings);
    }

    private static string Title(JsonElement season, string suffix = "")
    {
        var total = Int(season, "total_rounds");
        return Str(season, "name", L.Get("ui.bet.championship")) + $"  —  {Str(season, "vehicle_class", L.Get("ui.bet.unknown_class"))}"
            + (total > 0 ? $"  ({L.Get("ui.bet.round_of", Int(season, "current_round"), total)})" : "") + suffix;
    }

    private static ServerChampDetail Failed(string title, string message) => new(title, [new ServerChampLine(message, ServerChampTone.Muted)]);

    private async Task<ServerChampDetail> StandingsAsync(int id)
    {
        if (await SeasonAsync(id) is not { } data) return Failed(L.Get("x.championships"), L.Get("ui.bet.standings_failed"));
        var rows = new List<ServerChampLine>
        {
            new(L.Get("ui.bet.standings_header"), ServerChampTone.Yellow, 10, true),
            new($"{L.Get("ui.bet.col_pos"),-4}{L.Get("ui.bet.col_driver"),-22}{L.Get("ui.bet.col_races"),6}{L.Get("ui.bet.col_wins"),6}{L.Get("ui.bet.col_podiums"),6}{L.Get("ui.bet.col_dnf"),5}{L.Get("ui.bet.col_points"),8}", ServerChampTone.Muted, 10, true),
        };
        foreach (var d in data.Standings)
        {
            var player = Str(d, "is_player") is "ja" or "1";
            rows.Add(new ServerChampLine($"{Int(d, "position"),-4}{Trim(Str(d, "name"), 21),-22}{Int(d, "races"),6}{Int(d, "wins"),6}{Int(d, "podiums"),6}{Int(d, "dnfs"),5}{Int(d, "points"),8}",
                player ? ServerChampTone.Yellow : ServerChampTone.Normal, 11, player));
        }
        return new ServerChampDetail(Title(data.Season), rows);
    }

    private async Task<ServerChampDetail> FeedAsync(int id, string? driverRef)
    {
        var data = await SeasonAsync(id);
        var title = data is { } d ? Title(d.Season, "  —  " + L.Get("ui.bet.season_story")) : L.Get("ui.bet.season_story");
        var path = $"{Seasons}/{id}/feed" + (string.IsNullOrEmpty(driverRef) ? "" : "?driver_ref=" + Uri.EscapeDataString(driverRef));
        if (Items(await get(path), "feed") is not { } feed) return Failed(title, L.Get("ui.bet.story_failed"));
        var drivers = new List<ServerChampDriver> { new(L.Get("ui.bet.story_all_drivers"), "") };
        foreach (var driver in data?.Standings ?? [])
            if (Str(driver, "driver_ref") is { Length: > 0 } reference) drivers.Add(new ServerChampDriver(Str(driver, "name", reference), reference));
        var rows = new List<ServerChampLine>();
        var lastRound = int.MinValue;
        foreach (var item in feed)
        {
            var round = Int(item, "round_number");
            if (round != lastRound) { rows.Add(new ServerChampLine(L.Get("ui.bet.round_n", round), ServerChampTone.Yellow, 10, true)); lastRound = round; }
            rows.Add(new ServerChampLine(Str(item, "driver_name", "?"), ServerChampTone.Teal, 12, true));
            rows.Add(new ServerChampLine(Str(item, "body"), ServerChampTone.Normal, 12, false, true));
        }
        if (rows.Count == 0) rows.Add(new ServerChampLine(L.Get("ui.bet.story_empty"), ServerChampTone.Muted));
        return new ServerChampDetail(title, rows, drivers);
    }

    private async Task<ServerChampDetail> RoundAsync(ServerChampNode node)
    {
        var title = await SeasonAsync(node.SeasonId) is { } d ? Title(d.Season, "  —  " + L.Get("ui.bet.round_n", node.Round)) : L.Get("ui.bet.round_title", node.Round);
        if (!node.Raced)
            return new ServerChampDetail(title,
            [
                new(L.Get("ui.bet.round_todo", node.Round), ServerChampTone.Teal, 12, true),
                new(L.Get("ui.bet.on_programme", node.Track.Length > 0 ? node.Track : L.Get("ui.bet.unplanned_circuit")), ServerChampTone.Muted),
                new(L.Get("ui.bet.drive_it"), ServerChampTone.Muted),
            ]);
        var results = Items(await get($"{Seasons}/{node.SeasonId}/rounds?round={node.Round}"), "results") ?? [];
        if (results.Count == 0) return Failed(title, L.Get("ui.bet.no_result"));
        var circuit = results.Select(x => Str(x, "track")).FirstOrDefault(x => x.Length > 0) ?? node.Track;
        var rows = new List<ServerChampLine>
        {
            new(L.Get("ui.bet.result_header", node.Round) + (circuit.Length > 0 ? $" — {circuit.ToUpperInvariant()}" : ""), ServerChampTone.Yellow, 10, true),
            new($"{L.Get("ui.bet.col_pos"),-5}{L.Get("ui.bet.col_driver"),-24}{L.Get("ui.bet.col_points"),8}", ServerChampTone.Muted, 10, true),
        };
        foreach (var entry in results.OrderBy(x => Dnf(x) ? 1 : 0).ThenBy(x => Int(x, "finish_position", int.MaxValue)))
        {
            var position = Int(entry, "finish_position");
            var prefix = Dnf(entry) ? "DNF  " : position > 0 ? $"{position,-5}" : "—    ";
            rows.Add(new ServerChampLine($"{prefix}{Trim(Str(entry, "name"), 23),-24}{Int(entry, "points_awarded"),8}", Dnf(entry) ? ServerChampTone.Muted : ServerChampTone.Normal));
        }
        return new ServerChampDetail(title, rows);
    }

    private static bool Dnf(JsonElement entry) => Str(entry, "dnf") is "ja" or "1";

    private static List<JsonElement>? Items(JsonElement? body, string key) =>
        body is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : null;

    // The server sends booleans and numbers either way; "ja"/"nee" is what Windows reads them as.
    private static string Str(JsonElement e, string key, string fallback = "")
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(key, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? fallback,
            JsonValueKind.Number => v.ToString(),
            JsonValueKind.True => "ja",
            JsonValueKind.False => "nee",
            _ => fallback,
        };
    }

    private static int Int(JsonElement e, string key, int fallback = 0) => int.TryParse(Str(e, key), NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : fallback;

    private static decimal Dec(JsonElement e, string key) => decimal.TryParse(Str(e, key), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : 0m;

    private static string Trim(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    private static string LapTime(decimal seconds) => PitCrewSharp.Core.Timing.LapTimeText.Format(seconds);
}
