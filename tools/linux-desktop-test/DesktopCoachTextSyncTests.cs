using System.Net;
using System.Text;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

internal static class DesktopCoachTextSyncTests
{
    private sealed class Server : HttpMessageHandler
    {
        public string Body = "{}";
        public TaskCompletionSource? Hold;
        public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Query = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/api/login") return Json("{\"token\":\"synthetic\",\"username\":\"Driver\",\"user_id\":1}");
            if (request.RequestUri.AbsolutePath == "/api/coaching/responses/sync")
            {
                Query = request.RequestUri.Query;
                Entered.TrySetResult();
                if (Hold is { } hold) await hold.Task;
                return Json(Body);
            }
            return Json("{}");
        }
        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        var root = Path.Combine(fixture, "coach-text-server");
        var server = new Server();
        LinuxDesktopHost Make(bool offline = false) => new(root, offline, () => new PitCrewApiClient(server) { BaseUrl = "http://127.0.0.1:9" }, retentionDelay: TimeSpan.FromHours(1), autoChampionshipSync: false);
        await using (var host = Make())
        {
            check("coach text download requires login", await host.RefreshServerCoachTextsAsync(host.ProfileToken, "en") == null, null);
            await host.LoginAsync("Driver", "synthetic");
            var trigger = host.Responses.GetTriggerTypes("Jack").First();
            string row(string value) => System.Text.Json.JsonSerializer.Serialize(new { responses = new[] { new { coach = "Jack", trigger_type = trigger, variant_index = 0, response_text = value, updated_unix = 4102444800L } } });
            server.Body = row("Synthetic published coach line");
            var result = await host.RefreshServerCoachTextsAsync(host.ProfileToken, "en");
            check("coach published line downloaded and applied", result == 1 && host.Responses.DefaultTexts("en", "Jack", trigger)?.Single() == "Synthetic published coach line", result?.ToString());
            check("coach request includes language and built-in date", server.Query.Contains("lang=en") && server.Query.Contains("since="), server.Query);
            check("coach published line cached", File.Exists(Path.Combine(root, "coach_texts_server.json")), null);
            host.Responses.SetUserTexts("Jack", "en", new Dictionary<string, List<string>> { [trigger] = ["My own line"] });
            server.Body = row("Second published line");
            await host.RefreshServerCoachTextsAsync(host.ProfileToken, "en");
            check("coach personal lines retain precedence", host.Responses.UserTexts("en", "Jack", trigger)?.Single() == "My own line" && host.Responses.DefaultTexts("en", "Jack", trigger)?.Single() == "Second published line", null);
            server.Body = "{\"responses\":[{\"updated_unix\":4102444800,\"coach\":\"Jack\"}]}";
            check("malformed server rows do not erase the prior cache", await host.RefreshServerCoachTextsAsync(host.ProfileToken, "en") == null && host.Responses.DefaultTexts("en", "Jack", trigger)?.Single() == "Second published line", null);
            server.Body = "{\"responses\":[{\"coach\":\"Jack\",\"trigger_type\":\"x\",\"variant_index\":0,\"response_text\":\"old\"}]}";
            check("old server without timestamps does not erase the prior cache", await host.RefreshServerCoachTextsAsync(host.ProfileToken, "en") == null && host.Responses.DefaultTexts("en", "Jack", trigger)?.Single() == "Second published line", null);
            server.Body = row("Late line"); server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously); server.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = host.RefreshServerCoachTextsAsync(host.ProfileToken, "en");
            await server.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await host.LogoutAsync(); server.Hold.SetResult();
            check("late response after logout cannot overwrite the cache", await pending == null && host.Responses.DefaultTexts("en", "Jack", trigger)?.Single() == "Second published line", null);
        }
        await using var reopened = Make(offline: true);
        var known = reopened.Responses.GetTriggerTypes("Jack").First();
        check("published lines are restored offline after restart", reopened.Responses.DefaultTexts("en", "Jack", known)?.Single() == "Second published line", null);
        check("offline mode does not download", await reopened.RefreshServerCoachTextsAsync(reopened.ProfileToken, "en") == null, null);

        var brokenRoot = Path.Combine(fixture, "coach-text-corrupt");
        Directory.CreateDirectory(brokenRoot);
        File.WriteAllText(Path.Combine(brokenRoot, "coach_texts_server.json"), "{\"en\":[{\"Coach\":\"Jack\",\"Trigger\":null,\"Index\":0,\"Text\":\"broken\",\"UpdatedUnix\":4102444800}]}");
        await using var broken = new LinuxDesktopHost(brokenRoot, offline: true, retentionDelay: TimeSpan.FromHours(1));
        check("corrupt cache cannot prevent the host opening", broken.Responses.GetTriggerTypes("Jack").Count > 0, null);

        var readOnlyRoot = Path.Combine(fixture, "coach-text-cache-failure");
        Directory.CreateDirectory(Path.Combine(readOnlyRoot, "coach_texts_server.json"));
        var secondServer = new Server();
        await using var noCache = new LinuxDesktopHost(readOnlyRoot, false, () => new PitCrewApiClient(secondServer) { BaseUrl = "http://127.0.0.1:9" }, retentionDelay: TimeSpan.FromHours(1), autoChampionshipSync: false);
        string diagnostic = ""; noCache.Diagnostic += message => diagnostic += message;
        var login = await noCache.LoginAsync("Driver", "synthetic");
        var name = noCache.Responses.GetTriggerTypes("Jack").First();
        secondServer.Body = System.Text.Json.JsonSerializer.Serialize(new { responses = new[] { new { coach = "Jack", trigger_type = name, variant_index = 0, response_text = "Available for this session", updated_unix = 4102444800L } } });
        var profile = noCache.ProfileToken;
        var noCacheResult = await noCache.RefreshServerCoachTextsAsync(profile, "en");
        check("cache write failure still applies the download for this session", login.Success && noCacheResult == 1 && noCache.Responses.DefaultTexts("en", "Jack", name)?.Single() == "Available for this session", diagnostic);
    }
}
