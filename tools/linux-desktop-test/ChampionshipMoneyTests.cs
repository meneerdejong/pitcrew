using System.Net;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

/// <summary>
/// The client's half of the money rules, each failure injected. The fake server keeps what the real one keeps: a result per
/// round, a book that pays once. The real server's half, and this client against it, are in the Server repo.
/// </summary>
internal static class ChampionshipMoneyTests
{
    private sealed class Server : HttpMessageHandler
    {
        public readonly List<string> Calls = [];
        public readonly List<string> UploadBodies = [];
        public readonly Dictionary<int, string> Rounds = [];
        public readonly HashSet<int> Paid = [];
        public int Payouts, TitlePayouts, Revision;
        /// <summary>The server does the work, then the answer never arrives.</summary>
        public string? LoseAnswerOnce;
        public string? DownOnce;
        public bool Down, OldServer, TitleTie;
        public TaskCompletionSource? Pause;
        public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Count(string part) { lock (Calls) return Calls.Count(c => c.Contains(part, StringComparison.Ordinal)); }

        private static HttpResponseMessage Reply(HttpStatusCode status, string body) => new(status)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(token);
            if (path == "/api/login") return Reply(HttpStatusCode.OK, "{\"token\":\"synthetic\",\"username\":\"Driver\",\"user_id\":1}");
            if (!path.StartsWith("/api/championship/", StringComparison.Ordinal)) return Reply(HttpStatusCode.OK, "{}");
            lock (Calls) Calls.Add($"{request.Method} {path}");
            if (OldServer) return Reply(HttpStatusCode.NotFound, "{}");
            if (Down) throw new HttpRequestException("server down");
            if (DownOnce != null && path.EndsWith(DownOnce, StringComparison.Ordinal)) { DownOnce = null; throw new HttpRequestException("server down"); }
            if (Pause is { } pause) { Entered.TrySetResult(); await pause.Task; }
            var reply = Handle(request.Method, path, body);
            if (LoseAnswerOnce != null && path.EndsWith(LoseAnswerOnce, StringComparison.Ordinal))
            {
                LoseAnswerOnce = null;
                throw new HttpRequestException("answer lost after the server did the work");
            }
            return reply;
        }

        private HttpResponseMessage Handle(HttpMethod method, string path, string body)
        {
            if (path == "/api/championship/secure/seasons") return Reply(HttpStatusCode.Created, "{\"success\":true,\"season_id\":42}");
            if (path.EndsWith("/status", StringComparison.Ordinal))
            {
                var rows = string.Join(",", Rounds.Select(r => $"{{\"round_number\":{r.Key},\"event_id\":\"{r.Value}\",\"book\":\"closed\"}}"));
                return Reply(HttpStatusCode.OK, $"{{\"success\":true,\"revision\":{Revision},\"rounds\":[{rows}]}}");
            }
            if (path.EndsWith("/rounds", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(body);
                var number = doc.RootElement.GetProperty("round_number").GetInt32();
                var id = doc.RootElement.GetProperty("event_id").GetString()!;
                lock (UploadBodies) UploadBodies.Add(body);
                if (Rounds.TryGetValue(number, out var recorded))
                    return recorded == id ? Reply(HttpStatusCode.OK, "{\"success\":true,\"replayed\":true}") : Reply(HttpStatusCode.Conflict, "{\"code\":\"round_conflict\"}");
                if (doc.RootElement.GetProperty("expected_revision").GetInt32() != Revision) return Reply(HttpStatusCode.Conflict, "{\"code\":\"revision_conflict\"}");
                Rounds[number] = id; Revision++;
                return Reply(HttpStatusCode.Created, "{\"success\":true}");
            }
            if (path.EndsWith("/settle", StringComparison.Ordinal) && path.Contains("/rounds/", StringComparison.Ordinal))
            {
                var number = int.Parse(path.Split('/')[^2]);
                using var doc = JsonDocument.Parse(body);
                if (!Rounds.TryGetValue(number, out var recorded)) return Reply(HttpStatusCode.Conflict, "{\"code\":\"no_result\"}");
                if (recorded != doc.RootElement.GetProperty("event_id").GetString()) return Reply(HttpStatusCode.Conflict, "{\"code\":\"event_mismatch\"}");
                if (Paid.Add(number)) Payouts++;
                return Reply(HttpStatusCode.OK, "{\"success\":true,\"book\":true}");
            }
            if (path.EndsWith("/title-book/settle", StringComparison.Ordinal))
            {
                if (TitleTie) return Reply(HttpStatusCode.Conflict, "{\"code\":\"title_tie\"}");
                TitlePayouts = 1;
                return Reply(HttpStatusCode.OK, "{\"success\":true,\"book\":true}");
            }
            return Reply(HttpStatusCode.Created, "{\"success\":true,\"race_id\":7,\"championship_id\":8}");
        }
    }

    private static async Task<LinuxDesktopHost> Open(string root, Server server)
    {
        var host = new LinuxDesktopHost(root, offline: false, apiFactory: () => new PitCrewApiClient(server) { BaseUrl = "http://127.0.0.1:9" }, retentionDelay: TimeSpan.FromHours(1), autoChampionshipSync: false);
        await host.LoginAsync("Driver", "synthetic");
        return host;
    }

    private static async Task<(LinuxDesktopHost Host, string Path)> Season(string root, Server server, int rounds = 2)
    {
        var host = await Open(root, server);
        host.Championship.Generate("GT3", 3, 5, Enumerable.Range(1, rounds).Select(n => new SeasonRound { RoundNumber = n, Laps = 10 }).ToList(), "nl", "Driver");
        host.Championship.Start();
        return (host, Path.Combine(host.ProfileDirectory, "championship.json"));
    }

    /// <summary>What the controller stores after a race, written as a restart would find it.</summary>
    private static string Drive(string path, int number, Action<PendingChampionshipRound>? change = null, string? eventId = null)
    {
        var state = SeasonStore.Load(path);
        var results = state.Drivers.Select((d, i) => new ChampionshipRoundResult
        {
            DriverRef = d.Id.ToString(), Name = d.Name, Position = i + 2, Dnf = false, PointsAwarded = ChampionshipEngine.PointsFor(i + 2),
        }).ToList();
        results.Add(new ChampionshipRoundResult { DriverRef = "player", Name = "Driver", Position = 1, Dnf = false, PointsAwarded = 25 });
        var round = new PendingChampionshipRound
        {
            SeasonId = state.SeasonId, RoundNumber = number, EventId = eventId ?? Guid.NewGuid().ToString("N"), Track = "Synthetic", ClassificationComplete = true, Results = results,
            StartObservation = new ChampionshipStartObservation { BeforeFrameComplete = true, RacingFrameComplete = true, SameMappedField = true, MatchesChampionshipField = true },
        };
        change?.Invoke(round);
        state.PendingRounds.Add(round);
        state.Calendar.First(r => r.RoundNumber == number).Completed = true;
        state.CurrentRound = number + 1;
        SeasonStore.Save(path, state);
        return round.EventId;
    }

    /// <summary>
    /// The real client against the real routes (Server: tests/test_secure_client_live.py), step by step on stdin, so the test can
    /// place bets and lose answers in between. Prints the sync state after each step.
    /// </summary>
    public static async Task<int> Live(string url, string fixture)
    {
        LinuxDesktopHost Make() => new(fixture, offline: false, apiFactory: () => new PitCrewApiClient { BaseUrl = url }, retentionDelay: TimeSpan.FromHours(1), autoChampionshipSync: false);
        async Task<LinuxDesktopHost> Login() { var made = Make(); await made.LoginAsync("owner", "synthetic"); return made; }
        var host = await Login();
        if (!host.Api.IsLoggedIn) { Console.WriteLine("LOGIN-FAILED"); return 1; }
        host.Championship.Generate("GT3", 3, 5, [new SeasonRound { RoundNumber = 1, Laps = 10 }, new SeasonRound { RoundNumber = 2, Laps = 10 }], "nl", "Driver");
        host.Championship.Start();
        var path = Path.Combine(host.ProfileDirectory, "championship.json");
        void Say(string step, ChampionshipSyncStatus status, LinuxDesktopHost current)
        {
            var season = current.Championship.Snapshot.Season!;
            Console.WriteLine($"{step} {status.State} {status.Round} season={season.ServerSeasonId} pending={season.PendingRounds.Count} queue={string.Join(",", season.PendingRounds.Select(r => r.SyncState))} title={season.Server.TitleSettled}");
        }
        while (Console.ReadLine() is { } line)
        {
            var parts = line.Split(' ');
            if (parts[0] == "sync") Say(line, await host.SyncChampionshipAsync(host.ProfileToken), host);
            else if (parts[0] == "drive") { await host.DisposeAsync(); Drive(path, int.Parse(parts[1])); host = await Login(); Say(line, new(ChampionshipSyncState.Idle), host); }
            else if (parts[0] == "restart") { await host.DisposeAsync(); host = await Login(); Say(line, new(ChampionshipSyncState.Idle), host); }
            else break;
        }
        await host.DisposeAsync();
        return 0;
    }

    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        var index = 0;
        string Root() => Path.Combine(fixture, "money-" + ++index);
        static string Text(LinuxDesktopHost host) => host.ChampionshipSyncText;

        { // The whole way
            var server = new Server();
            var (host, path) = await Season(Root(), server, rounds: 1);
            var first = await host.SyncChampionshipAsync(host.ProfileToken);
            check("A new season registers protected, then opens its race and title book", first.State == ChampionshipSyncState.UpToDate && server.Count("/secure/seasons") >= 3
                && server.Count("/rounds/1/book") == 1 && server.Count("/title-book") == 1 && host.Championship.Snapshot.Season!.Server.Protected, string.Join(" | ", server.Calls));
            await host.DisposeAsync();
            Drive(path, 1);
            host = await Open(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(path)))!, server);
            var done = await host.SyncChampionshipAsync(host.ProfileToken);
            check("A proven round uploads, pays once and leaves the queue; the title follows", done.State == ChampionshipSyncState.UpToDate && server.Payouts == 1 && server.TitlePayouts == 1
                && host.Championship.Snapshot.Season!.PendingRounds.Count == 0 && host.Championship.Snapshot.Season!.Server.TitleSettled, string.Join(" | ", server.Calls));
            var calls = server.Calls.Count;
            await host.SyncChampionshipAsync(host.ProfileToken);
            check("A finished season sends nothing more", server.Calls.Count == calls, string.Join(" | ", server.Calls));
            await host.DisposeAsync();
        }

        { // Answer lost after the upload was applied
            var server = new Server();
            var root = Root();
            var (host, path) = await Season(root, server);
            await host.SyncChampionshipAsync(host.ProfileToken); await host.DisposeAsync();
            Drive(path, 1);
            server.LoseAnswerOnce = "/rounds";
            host = await Open(root, server);
            var first = await host.SyncChampionshipAsync(host.ProfileToken);
            check("A lost upload answer keeps the round queued, marked as waiting", first.State == ChampionshipSyncState.Waiting && server.Rounds.Count == 1 && server.Payouts == 0
                && host.Championship.Snapshot.Season!.PendingRounds.Single().SyncState == ChampionshipRoundSync.Waiting, first.ToString());
            await host.DisposeAsync();
            host = await Open(root, server);
            var second = await host.SyncChampionshipAsync(host.ProfileToken);
            check("After a restart the same bytes go again and the book pays once", second.State == ChampionshipSyncState.UpToDate && server.UploadBodies.Count == 2
                && server.UploadBodies[0] == server.UploadBodies[1] && server.Payouts == 1, second.ToString());
            await host.DisposeAsync();
        }

        { // Answer lost after the settlement was applied
            var server = new Server();
            var root = Root();
            var (host, path) = await Season(root, server);
            await host.SyncChampionshipAsync(host.ProfileToken); await host.DisposeAsync();
            Drive(path, 1);
            server.LoseAnswerOnce = "/rounds/1/settle";
            host = await Open(root, server);
            var first = await host.SyncChampionshipAsync(host.ProfileToken);
            var state = host.Championship.Snapshot.Season!.PendingRounds.Single().SyncState;
            await host.SyncChampionshipAsync(host.ProfileToken);
            check("A lost settle answer repeats the settle, not the upload, and pays once", first.State == ChampionshipSyncState.Waiting && state == ChampionshipRoundSync.Uploaded
                && server.Payouts == 1 && server.UploadBodies.Count == 1 && server.Count("/rounds/1/settle") == 2 && host.Championship.Snapshot.Season!.PendingRounds.Count == 0, null);
            await host.DisposeAsync();
        }

        { // Crash between the upload and the settlement
            var server = new Server();
            var root = Root();
            var (host, path) = await Season(root, server);
            await host.SyncChampionshipAsync(host.ProfileToken); await host.DisposeAsync();
            Drive(path, 1);
            server.DownOnce = "/rounds/1/settle";
            host = await Open(root, server);
            await host.SyncChampionshipAsync(host.ProfileToken); await host.DisposeAsync();
            check("An uploaded round survives a restart as uploaded", SeasonStore.Load(path).PendingRounds.Single().SyncState == ChampionshipRoundSync.Uploaded, null);
            host = await Open(root, server);
            await host.SyncChampionshipAsync(host.ProfileToken);
            check("After the restart only the settle runs", server.UploadBodies.Count == 1 && server.Payouts == 1 && SeasonStore.Load(path).PendingRounds.Count == 0, null);
            await host.DisposeAsync();
        }

        { // A server state from before the local save
            var server = new Server();
            var root = Root();
            var (host, path) = await Season(root, server);
            await host.SyncChampionshipAsync(host.ProfileToken); await host.DisposeAsync();
            var mine = Drive(path, 1);
            server.Rounds[1] = mine; server.Revision = 1;
            host = await Open(root, server);
            var status = await host.SyncChampionshipAsync(host.ProfileToken);
            check("A round the server already has as ours replays and pays once", status.State == ChampionshipSyncState.UpToDate && server.Payouts == 1, status.ToString());
            await host.DisposeAsync();
        }

        { // Two clients, two results
            var server = new Server();
            var root = Root();
            var (host, path) = await Season(root, server);
            await host.SyncChampionshipAsync(host.ProfileToken); await host.DisposeAsync();
            Drive(path, 1); Drive(path, 2);
            server.Rounds[1] = "event-of-the-other-pc"; server.Revision = 1;
            host = await Open(root, server);
            var status = await host.SyncChampionshipAsync(host.ProfileToken);
            check("Another client's result stops the queue visibly and settles nothing", status is { State: ChampionshipSyncState.ReviewConflict, Round: 1 } && server.Payouts == 0
                && server.Rounds.Count == 1 && server.UploadBodies.Count == 1 && Text(host) == PitCrewSharp.Services.Localization.L.Get("ui.champ.sync.review_conflict", 1), status.ToString());
            var again = await host.SyncChampionshipAsync(host.ProfileToken);
            check("A round waiting for a person is not retried", again.State == ChampionshipSyncState.ReviewConflict && server.UploadBodies.Count == 1, null);
            await host.DisposeAsync();
        }

        { // Stale revision
            var server = new Server();
            var root = Root();
            var (host, path) = await Season(root, server);
            await host.SyncChampionshipAsync(host.ProfileToken); await host.DisposeAsync();
            Drive(path, 2);
            host = await Open(root, server);
            var status = await host.SyncChampionshipAsync(host.ProfileToken);
            check("A round out of order is refused and goes to a person", status is { State: ChampionshipSyncState.ReviewConflict, Round: 2 } && server.Rounds.Count == 0 && server.Payouts == 0, status.ToString());
            await host.DisposeAsync();
        }

        foreach (var (name, change) in new (string, Action<PendingChampionshipRound>)[]
        {
            ("marked incomplete", r => r.ClassificationComplete = false),
            ("missing a driver", r => r.Results.RemoveAt(0)),
            ("without the player", r => r.Results.RemoveAll(x => x.DriverRef == "player")),
            ("with a double position", r => r.Results[0].Position = r.Results[1].Position),
            ("without points for a driver", r => r.Results[0].PointsAwarded = null),
        })
        {
            var server = new Server();
            var root = Root();
            var (host, path) = await Season(root, server);
            await host.SyncChampionshipAsync(host.ProfileToken); await host.DisposeAsync();
            Drive(path, 1, change);
            host = await Open(root, server);
            var status = await host.SyncChampionshipAsync(host.ProfileToken);
            check($"A result {name} is never sent and is shown", status is { State: ChampionshipSyncState.ReviewIncomplete, Round: 1 } && server.UploadBodies.Count == 0 && server.Payouts == 0
                && SeasonStore.Load(path).PendingRounds.Count == 1, status.ToString());
            await host.DisposeAsync();
        }

        { // A result from before events existed
            var server = new Server();
            var root = Root();
            var (host, path) = await Season(root, server);
            await host.SyncChampionshipAsync(host.ProfileToken); await host.DisposeAsync();
            Drive(path, 1, eventId: "");
            host = await Open(root, server);
            var status = await host.SyncChampionshipAsync(host.ProfileToken);
            check("A result without an event is not given a made-up one", status.State == ChampionshipSyncState.ReviewIncomplete && server.UploadBodies.Count == 0, status.ToString());
            await host.DisposeAsync();
        }

        foreach (var (name, change) in new (string, Action<PendingChampionshipRound>)[]
        {
            ("no start observation", r => r.StartObservation = null),
            ("an incomplete start frame", r => r.StartObservation!.RacingFrameComplete = false),
            ("a field that differs from the season", r => r.StartObservation!.MatchesChampionshipField = false),
        })
        {
            var server = new Server();
            var root = Root();
            var (host, path) = await Season(root, server, rounds: 2);
            await host.SyncChampionshipAsync(host.ProfileToken); await host.DisposeAsync();
            Drive(path, 1, change); Drive(path, 2);
            host = await Open(root, server);
            var status = await host.SyncChampionshipAsync(host.ProfileToken);
            check($"With {name} the standings go up, the book stays unpaid and the title waits", status is { State: ChampionshipSyncState.Held, Round: 1 } && server.Rounds.Count == 2
                && server.Paid.SetEquals([2]) && server.TitlePayouts == 0 && SeasonStore.Load(path).PendingRounds.Single().SyncState == ChampionshipRoundSync.Held, status.ToString());
            await host.DisposeAsync();
        }

        { // Tie
            var server = new Server { TitleTie = true };
            var root = Root();
            var (host, path) = await Season(root, server, rounds: 1);
            await host.SyncChampionshipAsync(host.ProfileToken); await host.DisposeAsync();
            Drive(path, 1);
            host = await Open(root, server);
            var status = await host.SyncChampionshipAsync(host.ProfileToken);
            check("A tied title stays open and is shown", status.State == ChampionshipSyncState.TitleTie && !SeasonStore.Load(path).Server.TitleSettled, status.ToString());
            await host.DisposeAsync();
        }

        { // Down and old servers
            var server = new Server { Down = true };
            var root = Root();
            var (host, path) = await Season(root, server);
            var status = await host.SyncChampionshipAsync(host.ProfileToken);
            check("A server that is down loses nothing", status.State == ChampionshipSyncState.Waiting && host.Championship.Snapshot.Season!.ServerSeasonId == 0, status.ToString());
            server.Down = false;
            await host.SyncChampionshipAsync(host.ProfileToken); await host.DisposeAsync();
            Drive(path, 1);
            server.OldServer = true;
            host = await Open(root, server);
            status = await host.SyncChampionshipAsync(host.ProfileToken);
            check("A server without these routes loses nothing", status.State == ChampionshipSyncState.Waiting && SeasonStore.Load(path).PendingRounds.Single().SyncState == ChampionshipRoundSync.Waiting, status.ToString());
            await host.DisposeAsync();
        }

        { // Local play
            var server = new Server();
            var root = Root();
            var (host, path) = await Season(root, server);
            await host.DisposeAsync();
            Drive(path, 1);
            host = await Open(root, server);
            var status = await host.SyncChampionshipAsync(host.ProfileToken);
            check("A season raced before registering stays local and sends nothing", status.State == ChampionshipSyncState.Local && server.Calls.Count == 0, string.Join(" | ", server.Calls));
            await host.DisposeAsync();
        }

        { // Offline
            var server = new Server();
            await using var host = new LinuxDesktopHost(Root(), offline: true, apiFactory: () => new PitCrewApiClient(server));
            await host.SyncChampionshipAsync(host.ProfileToken);
            check("Offline sends nothing", server.Calls.Count == 0, null);
        }

        { // Two runs at once
            var server = new Server();
            var root = Root();
            var (host, path) = await Season(root, server);
            await host.SyncChampionshipAsync(host.ProfileToken); await host.DisposeAsync();
            Drive(path, 1);
            server.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
            host = await Open(root, server);
            var runs = Enumerable.Range(0, 4).Select(_ => host.SyncChampionshipAsync(host.ProfileToken)).ToArray();
            await server.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            server.Pause.TrySetResult(); server.Pause = null;
            await Task.WhenAll(runs);
            for (var i = 0; i < 300 && (server.Payouts == 0 || host.Championship.Snapshot.Season!.PendingRounds.Count > 0); i++) await Task.Delay(10);
            check("Four triggers at once upload and pay once", server.UploadBodies.Count == 1 && server.Payouts == 1 && server.Count("/rounds/1/settle") == 1, string.Join(" | ", server.Calls));
            await host.DisposeAsync();
        }

        { // Logging out during a request
            var server = new Server();
            var root = Root();
            var (host, path) = await Season(root, server);
            await host.SyncChampionshipAsync(host.ProfileToken); await host.DisposeAsync();
            Drive(path, 1);
            server.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
            host = await Open(root, server);
            var run = host.SyncChampionshipAsync(host.ProfileToken);
            await server.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await host.LogoutAsync();
            server.Pause.TrySetResult(); server.Pause = null;
            await run;
            check("A logout during a run stops it before the next call", server.Count("/settle") == 0 && SeasonStore.Load(path).PendingRounds.Count == 1, string.Join(" | ", server.Calls));
            await host.DisposeAsync();
        }

        { // A replaced season
            var server = new Server();
            var root = Root();
            var (host, path) = await Season(root, server);
            await host.SyncChampionshipAsync(host.ProfileToken); await host.DisposeAsync();
            Drive(path, 1);
            host = await Open(root, server);
            server.Down = true;
            var uploaded = await host.SyncChampionshipAsync(host.ProfileToken);
            server.Down = false;
            host.Championship.Generate("GT3", 3, 5, [new SeasonRound { RoundNumber = 1, Laps = 10 }], "nl", "Driver");
            var fresh = host.Championship.Snapshot.Season!;
            var kept = fresh.PendingRounds.Count;
            host.Championship.Start();
            var calls = server.UploadBodies.Count;
            await host.SyncChampionshipAsync(host.ProfileToken);
            check("A new season starts with no ledger and sends nothing of the old one, whose records stay", !fresh.Server.Protected && fresh.ServerSeasonId == 0
                && server.UploadBodies.Count == calls && host.Championship.Snapshot.Season!.PendingRounds.Count == kept, uploaded.ToString());
            await host.DisposeAsync();
        }
    }
}
