using System.Net;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

internal static class DesktopCoachReviewTests
{
    private sealed class Server : HttpMessageHandler
    {
        public int Requests, OldRequests;
        public bool OldServer, DropReply, Malformed, CapabilityUnavailable, CapabilityMalformed, CapabilityNetworkFailure;
        public TaskCompletionSource? Hold, HoldCapability;
        public TaskCompletionSource CapabilityEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly Dictionary<string, string> Committed = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/login")
            {
                using var data = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var name = data.RootElement.GetProperty("username").GetString();
                return Reply(HttpStatusCode.OK, JsonSerializer.Serialize(new { token = "synthetic", username = name, user_id = name == "Driver" ? 1 : 2 }));
            }
            if (path == "/api/coaching/responses/submit") { OldRequests++; return Reply(HttpStatusCode.OK, "{}"); }
            if (path != "/api/coaching/responses/submit-idempotent") return Reply(HttpStatusCode.NotFound, "{}");
            if (request.Method == HttpMethod.Get)
            {
                CapabilityEntered.TrySetResult();
                if (HoldCapability != null) await HoldCapability.Task;
                if (OldServer) return Reply(HttpStatusCode.NotFound, "{}");
                if (CapabilityNetworkFailure) throw new HttpRequestException("synthetic network failure");
                if (CapabilityUnavailable) return Reply(HttpStatusCode.ServiceUnavailable, "{}");
                if (CapabilityMalformed) return Reply(HttpStatusCode.OK, "{invalid");
                return Reply(HttpStatusCode.OK, "{\"protocol\":\"coach-review-idempotent-v1\"}");
            }
            Requests++;
            if (OldServer) return Reply(HttpStatusCode.NotFound, "{}");
            var json = await request.Content!.ReadAsStringAsync(token);
            using var body = JsonDocument.Parse(json);
            var id = body.RootElement.GetProperty("request_id").GetString()!;
            var count = body.RootElement.GetProperty("responses").GetArrayLength();
            lock (Committed)
            {
                if (Committed.TryGetValue(id, out var existing) && existing != json) return Reply(HttpStatusCode.Conflict, "{}");
                Committed[id] = json;
            }
            Entered.TrySetResult();
            if (Hold != null) await Hold.Task;
            if (DropReply) { DropReply = false; throw new HttpRequestException("synthetic lost reply"); }
            if (Malformed) return Reply(HttpStatusCode.OK, JsonSerializer.Serialize(new { success = true, request_id = id, submitted = "not a number" }));
            return Reply(HttpStatusCode.OK, JsonSerializer.Serialize(new { success = true, request_id = id, submitted = count }));
        }
        private static HttpResponseMessage Reply(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    // A separate real .NET process starts a request and holds its HTTP response until the parent releases it.
    public static async Task<int> RaceChild(string root, string requestId)
    {
        var server = new Server { Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var host = new LinuxDesktopHost(root, false, () => new PitCrewApiClient(server) { BaseUrl = "http://127.0.0.1:9" }, retentionDelay: TimeSpan.FromHours(1), autoChampionshipSync: false);
        await host.LoginAsync("Race", "synthetic");
        var task = host.SubmitCoachReviewAsync(host.ProfileToken, requestId);
        await server.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Console.WriteLine("started"); Console.Out.Flush();
        await Console.In.ReadLineAsync();
        server.Hold.SetResult();
        return (await task).Success ? 0 : 1;
    }

    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        var server = new Server(); var root = Path.Combine(fixture, "coach-review");
        await using var host = new LinuxDesktopHost(root, false, () => new PitCrewApiClient(server) { BaseUrl = "http://127.0.0.1:9" }, retentionDelay: TimeSpan.FromHours(1), autoChampionshipSync: false);
        await host.LoginAsync("Driver", "synthetic");
        var profile = host.ProfileToken; var trigger = host.Responses.GetTriggerTypes("Jack").First();
        var baseline = host.Responses.DefaultTexts("en", "Jack", trigger) ?? [];
        var first = baseline.Concat(["My synthetic first line"]).ToList();
        check("review stores edited responses", LinuxCoachTexts.Set(host.Store, host.Responses, "Jack", "en", trigger, first), null);
        LinuxCoachTexts.Set(host.Store, host.Responses, "Jack", "en", trigger, first.Concat(["Removed sensitive draft"]).ToList());
        var removed = host.PrepareCoachReview(profile)!;
        var cancelled = host.CancelCoachReviewPreview(profile, removed.Id);
        LinuxCoachTexts.Set(host.Store, host.Responses, "Jack", "en", trigger, first);
        var preview = host.PrepareCoachReview(profile)!;
        check("unsent preview can be cancelled and corrected", cancelled && preview.Id != removed.Id && preview.Lines.All(x => x.Text != "Removed sensitive draft"), null);
        check("review preparation does not send and excludes defaults", preview.Lines.Count == 1 && preview.Lines[0].Text == "My synthetic first line" && server.Requests == 0, null);
        var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(start.FileName) == "dotnet") start.ArgumentList.Add(typeof(DesktopCoachReviewTests).Assembly.Location);
        start.ArgumentList.Add("--coach-review-lock-child");
        start.ArgumentList.Add(Path.Combine(host.ProfileDirectory, "coach_review.json.lock"));
        using (var child = Process.Start(start)!)
        {
            var ready = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var waiting = Task.Run(() => host.PrepareCoachReview(profile));
            await Task.Delay(250);
            var blocked = !waiting.IsCompleted;
            await child.StandardInput.WriteLineAsync("release"); await child.StandardInput.FlushAsync();
            var same = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            check("review profile lock also works across processes", ready == "locked" && blocked && same?.Id == preview.Id && child.ExitCode == 0, null);
        }
        server.OldServer = true;
        var old = await host.SubmitCoachReviewAsync(profile, preview.Id);
        check("old server never receives any POST and preview remains cancellable", !old.Success && old.Reason == "unsupported" && server.OldRequests == 0 && server.Requests == 0 && host.CancelCoachReviewPreview(profile, preview.Id), null);
        preview = host.PrepareCoachReview(profile)!;
        server.OldServer = false;
        server.CapabilityUnavailable = true;
        var unavailable = await host.SubmitCoachReviewAsync(profile, preview.Id);
        server.CapabilityUnavailable = false; server.CapabilityMalformed = true;
        var badProbe = await host.SubmitCoachReviewAsync(profile, preview.Id);
        server.CapabilityMalformed = false; server.CapabilityNetworkFailure = true;
        var disconnected = await host.SubmitCoachReviewAsync(profile, preview.Id);
        server.CapabilityNetworkFailure = false;
        check("capability failures are unconfirmed and do not freeze or send", unavailable.Reason == "unavailable" && badProbe.Reason == "unavailable" && disconnected.Reason == "unavailable" && !host.PrepareCoachReview(profile)!.Attempted && server.Requests == 0, null);
        server.Malformed = true;
        var malformed = await host.SubmitCoachReviewAsync(profile, preview.Id);
        check("malformed confirmation keeps the batch", !malformed.Success && host.PrepareCoachReview(profile)?.Id == preview.Id && !host.CancelCoachReviewPreview(profile, preview.Id), null);
        server.Malformed = false; server.OldServer = true;
        var afterAttempt404 = await host.SubmitCoachReviewAsync(profile, preview.Id);
        check("404 after an attempted POST is unconfirmed", !afterAttempt404.Success && afterAttempt404.Reason == "unconfirmed" && !host.CancelCoachReviewPreview(profile, preview.Id), null);
        server.OldServer = false; server.DropReply = true; server.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously); server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var send = host.SubmitCoachReviewAsync(profile, preview.Id);
        await server.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        check("a batch cannot be cancelled after the network attempt starts", !host.CancelCoachReviewPreview(profile, preview.Id) && host.PrepareCoachReview(profile)!.Attempted, null);
        LinuxCoachTexts.Set(host.Store, host.Responses, "Jack", "en", trigger, first.Concat(["A later synthetic line"]).ToList());
        server.Hold.SetResult();
        var unknown = await send;
        check("lost reply retains immutable batch", !unknown.Success && host.PrepareCoachReview(profile)!.Id == preview.Id && server.Committed.Count == 1, null);
        var retry = await host.SubmitCoachReviewAsync(profile, preview.Id);
        check("retry reuses ID and does not submit twice", retry.Success && retry.Submitted == 1 && server.Committed.Count == 1, null);
        var later = host.PrepareCoachReview(profile)!;
        check("concurrent edit remains for a later review", later.Lines.Count == 1 && later.Lines[0].Text == "A later synthetic line", null);
        await host.LogoutAsync();
        await host.LoginAsync("Other", "synthetic");
        check("another profile cannot use the preview", host.PrepareCoachReview(host.ProfileToken) == null && !(await host.SubmitCoachReviewAsync(host.ProfileToken, later.Id)).Success, null);
        await host.LogoutAsync(); await host.LoginAsync("Driver", "synthetic");
        check("original profile retains its pending preview", host.PrepareCoachReview(host.ProfileToken)?.Id == later.Id, null);
        var file = Path.Combine(host.ProfileDirectory, "coach_review.json");
        var original = File.ReadAllText(file); File.WriteAllText(file, "{invalid");
        var requestsBefore = server.Requests; bool refused = false;
        try { host.PrepareCoachReview(host.ProfileToken); } catch (JsonException) { refused = true; }
        check("corrupt review state is preserved and never sent", refused && File.ReadAllText(file) == "{invalid" && requestsBefore == server.Requests, null);
        File.WriteAllText(file, original);
        await host.LogoutAsync(); await host.LoginAsync("Bulk", "synthetic");
        profile = host.ProfileToken; trigger = host.Responses.GetTriggerTypes("Jack").First();
        var many = Enumerable.Range(0, 280).Select(i => i.ToString("D4") + new string('x', 1990)).ToList();
        check("large review fixture stores", LinuxCoachTexts.Set(host.Store, host.Responses, "Jack", "en", trigger, many), null);
        var chunk = host.PrepareCoachReview(profile)!;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { request_id = chunk.Id, responses = chunk.Lines.Select(x => new { coach = x.Coach, trigger_type = x.Trigger, lang = x.Language, response_text = x.Text }).ToArray() }).Length;
        var chunkSent = await host.SubmitCoachReviewAsync(profile, chunk.Id);
        var rest = host.PrepareCoachReview(profile);
        check("large reviews split below request limit without losing lines", chunkSent.Success && bytes <= 512_000 && chunk.Lines.Count < many.Count && rest != null && chunk.Lines.Count + rest.Lines.Count == many.Count, $"bytes={bytes}");

        await host.LogoutAsync(); await host.LoginAsync("Race", "synthetic");
        profile = host.ProfileToken; trigger = host.Responses.GetTriggerTypes("Jack").First();
        LinuxCoachTexts.Set(host.Store, host.Responses, "Jack", "en", trigger, ["Parallel synthetic line"]);
        var race = host.PrepareCoachReview(profile)!;
        server.HoldCapability = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.CapabilityEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRequest = host.SubmitCoachReviewAsync(profile, race.Id);
        await server.CapabilityEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var childStart = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(childStart.FileName) == "dotnet") childStart.ArgumentList.Add(typeof(DesktopCoachReviewTests).Assembly.Location);
        childStart.ArgumentList.Add("--coach-review-race-child"); childStart.ArgumentList.Add(root); childStart.ArgumentList.Add(race.Id);
        using (var child = Process.Start(childStart)!)
        {
            var started = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            server.OldServer = true; server.HoldCapability.SetResult();
            var concurrent = await firstRequest.WaitAsync(TimeSpan.FromSeconds(5));
            check("failed capability does not claim unsent when another process started", started == "started" && concurrent.Reason == "unconfirmed" && !host.CancelCoachReviewPreview(profile, race.Id), concurrent.Reason);
            await child.StandardInput.WriteLineAsync("release"); await child.StandardInput.FlushAsync();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            check("parallel request completed with the shared ID", child.ExitCode == 0 && host.PrepareCoachReview(profile) == null, null);
        }
    }
}
