using System.Net;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;


/// <summary>The server championship tree through the real API client against a fake server: what is asked when, and what the panes then say.</summary>
internal static class ServerChampionshipTests
{
    private sealed class Server : HttpMessageHandler
    {
        public readonly List<string> Asked = [];
        public bool Broken;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.PathAndQuery;
            Asked.Add(path);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Broken ? "{\"nothing\":1}" : Answer(path), Encoding.UTF8, "application/json") });
        }

        private static string Answer(string path) => path switch
        {
            "/api/championship/seasons" => """{"seasons":[{"id":"7","name":"GT3 Cup","total_rounds":3,"current_round":2},{"id":0,"name":"skip"},{"id":8,"name":"Open","current_round":1}]}""",
            "/api/championship/seasons/7" => """{"season":{"name":"GT3 Cup","vehicle_class":"GT3","total_rounds":3,"current_round":2,"external_ref":"local-1"},"standings":[{"position":1,"name":"Ann","driver_ref":"a b","races":1,"wins":1,"podiums":1,"dnfs":0,"points":25,"is_player":false},{"position":2,"name":"Me","driver_ref":"player","races":1,"wins":0,"podiums":1,"dnfs":0,"points":18,"is_player":true}]}""",
            "/api/championship/seasons/8" => """{"season":{"name":"Open","external_ref":"someone-else","total_rounds":2,"current_round":1},"standings":[]}""",
            "/api/championship/seasons/7/rounds" => """{"results":[{"round_number":1,"track":"Spa","name":"Me","finish_position":2},{"round_number":1,"track":"Spa","name":"Ann","finish_position":1}]}""",
            "/api/championship/seasons/8/rounds" => """{"results":[]}""",
            "/api/championship/seasons/7/rounds?round=1" => """{"results":[{"track":"Spa","name":"Out","finish_position":1,"dnf":true,"points_awarded":0},{"track":"Spa","name":"Ann","finish_position":2,"points_awarded":"25"}]}""",
            "/api/championship/seasons/7/rounds/1/laps" => """{"laps":[{"lap_number":1,"lap_time":"101.5","valid":true},{"lap_number":2,"lap_time":96.96,"valid":"ja"},{"lap_number":3,"lap_time":97,"valid":"nee"}]}""",
            "/api/championship/seasons/7/rounds/2/laps" => """{"laps":[],"reason":"gone"}""",
            "/api/championship/seasons/7/feed" => """{"feed":[{"round_number":1,"driver_name":"Ann","body":"Won it."},{"round_number":1,"driver_name":"Me","body":"Close."}]}""",
            "/api/championship/seasons/7/feed?driver_ref=a%20b" => """{"feed":[{"round_number":1,"driver_name":"Ann","body":"Won it."}]}""",
            _ => "{}"
        };
    }

    public static async Task Run(string root, Action<string, bool, string?> report)
    {
        void check(string name, bool okay) => report(name, okay, null);
        LocalizationService.Instance.SetLanguage("en");
        var server = new Server();
        var api = new PitCrewApiClient(server) { BaseUrl = "http://127.0.0.1:9" };
        var tree = new ServerChampionshipTree(api.GetJsonAsync);

        var (seasons, message) = await tree.LoadSeasonsAsync();
        check("champ_tree_first_level_asks_once", server.Asked.Count == 1);
        check("champ_tree_lists_seasons_skips_bad_ids", seasons.Count == 2 && message == null && seasons[0].SeasonId == 7 && seasons[0].Header.Contains("GT3 Cup"));
        check("champ_tree_progress_with_and_without_total", seasons[0].Header.Contains(L.Get("ui.bet.round_of", 2, 3)) && seasons[1].Header.Contains(L.Get("ui.bet.round_n", 1)));

        var local = new SeasonState { SeasonId = "local-1", Calendar = [new SeasonRound { RoundNumber = 1, TrackKey = "x" }, new SeasonRound { RoundNumber = 2, TrackKey = "Monza" }] };
        var rounds = await tree.LoadSeasonAsync(seasons[0], local);
        check("champ_tree_season_story_comes_first", rounds[0].Kind == ServerChampKind.Feed);
        check("champ_tree_raced_round_shows_winner", rounds[1] is { Kind: ServerChampKind.Round, Raced: true, Opens: true } r1 && r1.Header.Contains("Spa") && r1.Header.Contains("✓ Ann"));
        check("champ_tree_own_calendar_names_coming_round", rounds[2] is { Raced: false, Opens: false } r2 && r2.Header.Contains("Monza") && r2.Header.Contains(L.Get("ui.bet.still_to_drive")));
        check("champ_tree_round_without_plan_says_so", rounds[3].Header.Contains(L.Get("ui.bet.not_planned")));
        var someoneElse = await tree.LoadSeasonAsync(seasons[1], local);
        check("champ_tree_other_season_never_gets_our_calendar", someoneElse.Count == 3 && someoneElse.All(n => !n.Header.Contains("Monza")));

        var laps = await tree.LoadLapsAsync(rounds[1]);
        check("champ_tree_laps_best_and_invalid", laps.Count == 3 && laps[1] is { Tone: ServerChampTone.Purple } best && best.Header.Contains("1:36.960") && best.Header.Contains('★')
            && laps[2].Header.Contains(L.Get("ui.bet.invalid_lap")) && laps[2].Tone == ServerChampTone.Muted && laps[0].Tone == ServerChampTone.Normal);
        var empty = await tree.LoadLapsAsync(rounds[1] with { Round = 2 });
        check("champ_tree_laps_reason_from_server", empty.Count == 1 && empty[0].Header == "gone" && empty[0].Kind == ServerChampKind.Note);

        var standings = await tree.LoadDetailAsync(seasons[0]);
        check("champ_tree_standings_title_and_rows", standings!.Title.Contains("GT3 Cup") && standings.Title.Contains("GT3") && standings.Lines.Count == 4);
        check("champ_tree_player_stands_out", standings.Lines[3] is { Tone: ServerChampTone.Yellow, Bold: true } && standings.Lines[2].Tone == ServerChampTone.Normal);

        var round = await tree.LoadDetailAsync(rounds[1]);
        check("champ_tree_result_dnf_last", round!.Lines[2].Text.Contains("Ann") && round.Lines[2].Text.TrimEnd().EndsWith("25") && round.Lines[3].Text.StartsWith("DNF"));
        var todo = await tree.LoadDetailAsync(rounds[2]);
        check("champ_tree_coming_round_says_where", todo!.Lines.Any(l => l.Text.Contains("Monza")));

        var feed = await tree.LoadDetailAsync(rounds[0]);
        check("champ_tree_feed_has_picker_with_everyone_first", feed!.Drivers is { Count: 3 } d && d[0].Reference == "" && d[1].Reference == "a b");
        check("champ_tree_feed_groups_by_round", feed.Lines.Count(l => l.Text == L.Get("ui.bet.round_n", 1)) == 1 && feed.Lines.Any(l => l is { Text: "Close.", Wrap: true }));
        server.Asked.Clear();
        var one = await tree.LoadDetailAsync(rounds[0], "a b");
        check("champ_tree_feed_escapes_driver", server.Asked.Contains("/api/championship/seasons/7/feed?driver_ref=a%20b") && !one!.Lines.Any(l => l.Text == "Close."));

        server.Broken = true;
        var (none, failed) = await tree.LoadSeasonsAsync();
        check("champ_tree_bad_answer_is_a_message", none.Count == 0 && failed == L.Get("ui.bet.champs_failed"));
        check("champ_tree_bad_standings_is_a_message", (await tree.LoadDetailAsync(seasons[0]))!.Lines[0].Text == L.Get("ui.bet.standings_failed"));
        foreach (var key in new[] { "ui.bet.unknown_circuit", "ui.bet.lap_n", "ui.bet.invalid_lap" })
            foreach (var lang in new[] { "de", "en", "es", "fr", "it", "ko", "nl", "pl", "pt", "ru" })
            {
                LocalizationService.Instance.SetLanguage(lang);
                check($"champ_tree_text_{key}_{lang}", L.Get(key, 1) != key);
            }
        LocalizationService.Instance.SetLanguage("en");
    }
}
