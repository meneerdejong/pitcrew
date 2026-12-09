using System.Net;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

internal static class DesktopChampionshipSyncTests
{
    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        try
        {
            var wire = new Wire();
            await using var host = Host(Path.Combine(fixture, "champ-register"), wire);
            await host.Api.LoginAsync("Synthetic", "synthetic");
            Generate(host); host.Championship.Start();
            var original = host.Championship.Snapshot.Season!;
            var token = host.ProfileToken;
            var first = await host.RegisterChampionshipAsync(token);
            var reopened = new DesktopChampionshipController(host.Store, host.ProfileDirectory).Snapshot.Season;
            using var payload = JsonDocument.Parse(wire.Payloads.Single());
            var root = payload.RootElement;
            check("Championship registration sends the selected season to the protected endpoint and persists its ID",
                first.Status == ChampionshipRegistrationStatus.Registered && first.ServerSeasonId == 42
                && reopened?.ServerSeasonId == 42 && root.GetProperty("external_ref").GetString() == original.SeasonId
                && root.GetProperty("vehicle_class").GetString() == "GT3"
                && root.GetProperty("drivers").GetArrayLength() == original.Drivers.Count + 1, wire.Detail);
            var again = await host.RegisterChampionshipAsync(token);
            check("A saved championship registration is not resent", again.Status == ChampionshipRegistrationStatus.AlreadyRegistered
                && wire.Payloads.Count == 1, wire.Detail);
        }
        catch (Exception error) { check("Championship registration and persistence", false, error.ToString()); }

        try
        {
            var wire = new Wire { LoseFirstResponse = true };
            await using var host = Host(Path.Combine(fixture, "champ-retry"), wire);
            await host.Api.LoginAsync("Synthetic", "synthetic"); Generate(host); host.Championship.Start();
            var first = await host.RegisterChampionshipAsync(host.ProfileToken);
            var second = await host.RegisterChampionshipAsync(host.ProfileToken);
            check("A lost response recovers the existing ID with the same bytes", first.Status == ChampionshipRegistrationStatus.Failed
                && second.Status == ChampionshipRegistrationStatus.Registered && second.ServerSeasonId == 42
                && wire.Payloads.Count == 2 && wire.Payloads[0] == wire.Payloads[1], wire.Detail);
        }
        catch (Exception error) { check("Championship registration retry", false, error.ToString()); }

        try
        {
            var wire = new Wire { Pause = true };
            await using var host = Host(Path.Combine(fixture, "champ-replace"), wire);
            await host.Api.LoginAsync("Synthetic", "synthetic"); Generate(host); host.Championship.Start();
            var pending = host.RegisterChampionshipAsync(host.ProfileToken);
            await wire.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Generate(host); host.Championship.Start();
            var replacement = host.Championship.Snapshot.Season!.SeasonId;
            wire.Release.TrySetResult();
            var result = await pending;
            var current = host.Championship.Snapshot.Season!;
            check("A late registration cannot attach the old ID to a replacement season",
                result.Status == ChampionshipRegistrationStatus.Stale && current.SeasonId == replacement && current.ServerSeasonId == 0, wire.Detail);
        }
        catch (Exception error) { check("Championship season replacement boundary", false, error.ToString()); }

        try
        {
            var wire = new Wire { Pause = true };
            await using var host = Host(Path.Combine(fixture, "champ-profile"), wire);
            await host.Api.LoginAsync("Synthetic", "synthetic"); Generate(host); host.Championship.Start();
            var pending = host.RegisterChampionshipAsync(host.ProfileToken);
            await wire.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await host.LogoutAsync();
            wire.Release.TrySetResult();
            var result = await pending;
            check("A late registration cannot mutate a changed profile", result.Status == ChampionshipRegistrationStatus.Stale
                && host.Championship.Snapshot.Season?.ServerSeasonId != 42, wire.Detail);
        }
        catch (Exception error) { check("Championship profile boundary", false, error.ToString()); }

        try
        {
            var wire = new Wire();
            await using var host = new LinuxDesktopHost(Path.Combine(fixture, "champ-offline"), offline: true,
                apiFactory: () => new PitCrewApiClient(new Handler(wire)));
            Generate(host); host.Championship.Start();
            var result = await host.RegisterChampionshipAsync(host.ProfileToken);
            check("Offline championship starts locally without any registration request", host.Championship.Snapshot.Active
                && result.Status == ChampionshipRegistrationStatus.Offline && wire.Payloads.Count == 0, wire.Detail);
        }
        catch (Exception error) { check("Offline championship registration", false, error.ToString()); }
    }

    private static LinuxDesktopHost Host(string path, Wire wire) => new(path, offline: false,
        apiFactory: () => new PitCrewApiClient(new Handler(wire)));
    private static void Generate(LinuxDesktopHost host) => host.Championship.Generate("GT3", 3, 5,
        [new SeasonRound { RoundNumber = 1, Laps = 10 }], "nl", "Synthetic");

    private sealed class Wire
    {
        public readonly List<string> Payloads = [];
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool LoseFirstResponse, Pause;
        public string Detail => $"create requests: {Payloads.Count}";
    }
    private sealed class Handler(Wire wire) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/api/login") return Reply(HttpStatusCode.OK,
                "{\"token\":\"synthetic\",\"username\":\"Synthetic\",\"user_id\":1}");
            if (request.RequestUri.AbsolutePath != "/api/championship/secure/seasons") return Reply(HttpStatusCode.NotFound, "{}");
            wire.Payloads.Add(await request.Content!.ReadAsStringAsync());
            wire.Entered.TrySetResult();
            if (wire.Pause) await wire.Release.Task;
            if (wire.LoseFirstResponse && wire.Payloads.Count == 1) return Reply(HttpStatusCode.InternalServerError, "{}");
            return wire.LoseFirstResponse ? Reply(HttpStatusCode.OK, "{\"success\":true,\"season_id\":42,\"replayed\":true}")
                : Reply(HttpStatusCode.Created, "{\"success\":true,\"season_id\":42}");
        }
        private static HttpResponseMessage Reply(HttpStatusCode status, string body) => new(status)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
