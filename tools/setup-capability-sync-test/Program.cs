using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Services;

const string Address = "http://127.0.0.1:1";
const string Range = "game=RaceRoom&car=BMW%20Test%20%231%20%26%20Beta&car_class=DTM%202024";
const string SetupPath = "/api/setup-capabilities";
var car = new SetupCapabilityCar("RaceRoom", "BMW Test #1 & Beta", "DTM 2024");
var root = Directory.CreateTempSubdirectory("pitcrew-setup-capability-");
var storage = Path.Combine(root.FullName, "votes");
Environment.SetEnvironmentVariable(AppLog.FolderVariable, Path.Combine(root.FullName, "logs"));

try
{
    var first = new FakeServer();
    using (var api = new PitCrewApiClient(first) { BaseUrl = Address })
    {
        var service = new SetupCapabilityService(api, storage);
        first.Login("alice", 7);
        Check((await api.LoginAsync("alice", "test")).Success && service.IsSignedIn, "signed in as Alice");
        first.Expect(HttpMethod.Get, SetupPath + "?" + Range, "alice-token", Options(2, 0));
        Check(await service.RefreshAsync(car), "got votes for the exact game, car, and class");
        Check(Brake(service).Source == SetupCapabilitySource.Community, "two reports supply community evidence");

        first.Expect(HttpMethod.Put, SetupPath, "alice-token", Options(2, 1, "fixed"), state: "fixed");
        first.Expect(HttpMethod.Get, SetupPath + "?" + Range, "alice-token", Options(2, 1, "fixed"));
        Check(await service.SetAsync(car, SetupParam.BrakeBias, Axle.Both, SetupCapabilityState.Fixed) == SetupCapabilityWrite.Shared,
            "fixed observation is shared");
        var profile = SetupCatalog.For(car.Game, car.Car, car.CarClass);
        service.Apply(profile, car, own: false);
        service.Apply(profile, car, own: true);
        Check(SetupCapabilities.Evidence(profile, SetupParam.BrakeBias, Axle.Both) ==
              new SetupCapabilityEvidence(SetupCapabilityState.Fixed, SetupCapabilitySource.Own),
            "Carlo uses the player's fixed observation");
        Check(Brake(service) is { AdjustableVotes: 2, FixedVotes: 1, OwnState: SetupCapabilityState.Fixed, Pending: false },
            "the display distinguishes votes and own observation");

        first.Expect(HttpMethod.Put, SetupPath, "alice-token", null, HttpStatusCode.ServiceUnavailable, state: "unknown");
        Check(await service.SetAsync(car, SetupParam.BrakeBias, Axle.Both, SetupCapabilityState.Unknown) == SetupCapabilityWrite.Pending,
            "failed withdrawal stays pending");
        Check(Brake(service) is { OwnState: SetupCapabilityState.Unknown, Pending: true, State: SetupCapabilityState.Adjustable },
            "pending withdrawal restores the other drivers' evidence");
        first.Complete();
    }

    var second = new FakeServer();
    using (var api = new PitCrewApiClient(second) { BaseUrl = Address })
    {
        var service = new SetupCapabilityService(api, storage);
        Check(!service.IsSignedIn && Brake(service).OwnState == SetupCapabilityState.Unknown, "signed-out view hides own vote");
        second.Login("bob", 8);
        Check((await api.LoginAsync("bob", "test")).Success, "signed in as Bob after reopening storage");
        Check(Brake(service) is { OwnState: SetupCapabilityState.Unknown, Pending: false, FixedVotes: 0 },
            "Bob does not see Alice's cached answer or pending withdrawal");
        second.Expect(HttpMethod.Get, SetupPath + "?" + Range, "bob-token", Options(2, 1));
        Check(await service.RefreshAsync(car), "Bob's refresh sends no edit under Bob's account");
        Check(Brake(service) is { OwnState: SetupCapabilityState.Unknown, FixedVotes: 1, Pending: false },
            "Bob sees community counts and no own vote");

        api.Logout();
        second.Login("alice", 7);
        Check((await api.LoginAsync("alice", "test")).Success && Brake(service).Pending,
            "Alice's pending withdrawal survives a new service instance");
        second.Expect(HttpMethod.Put, SetupPath, "alice-token", Options(2, 0), state: "unknown");
        second.Expect(HttpMethod.Get, SetupPath + "?" + Range, "alice-token", Options(2, 0));
        Check(await service.RefreshAsync(car), "refresh retries the pending edit for Alice");
        Check(Brake(service) is { OwnState: SetupCapabilityState.Unknown, Pending: false, FixedVotes: 0 },
            "the acknowledged withdrawal disappears from the outbox");
        second.Complete();
    }

    Console.WriteLine("Setup capability sync smoke test passed.");
}
finally
{
    root.Delete(recursive: true);
}

SetupCapabilityRow Brake(SetupCapabilityService service) => service.GetRows(car)
    .Single(row => row.Parameter == SetupParam.BrakeBias && row.Axle == Axle.Both);

static object Options(int adjustable, int fixedVotes, string? mine = null) => new
{
    options = new[] { new { parameter = "BrakeBias", axle = "Both", adjustable, @fixed = fixedVotes, mine } },
};

static void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    Console.WriteLine($"PASS {description}");
}

file sealed class FakeServer : HttpMessageHandler
{
    private sealed record Step(HttpMethod Method, string Path, string? Token, object? Response, HttpStatusCode Status, string? State);
    private readonly Queue<Step> _steps = new();

    public void Login(string username, int id) => Expect(HttpMethod.Post, "/api/login", null,
        new { token = username + "-token", username, user_id = id });

    public void Expect(HttpMethod method, string path, string? token, object? response,
        HttpStatusCode status = HttpStatusCode.OK, string? state = null) =>
        _steps.Enqueue(new(method, path, token, response, status, state));

    public void Complete()
    {
        if (_steps.Count != 0) throw new InvalidOperationException($"{_steps.Count} expected requests were not made.");
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!_steps.TryDequeue(out var step) || request.Method != step.Method
            || request.RequestUri?.PathAndQuery != step.Path || request.Headers.Authorization?.Parameter != step.Token)
            throw new InvalidOperationException($"Unexpected setup sync request: {request.Method} {request.RequestUri?.PathAndQuery}");

        if (step.State != null)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var fields = body.RootElement;
            if (fields.GetProperty("game").GetString() != "RaceRoom" || fields.GetProperty("car").GetString() != "BMW Test #1 & Beta"
                || fields.GetProperty("car_class").GetString() != "DTM 2024" || fields.GetProperty("parameter").GetString() != "BrakeBias"
                || fields.GetProperty("axle").GetString() != "Both" || fields.GetProperty("state").GetString() != step.State)
                throw new InvalidOperationException("The contribution request did not preserve its exact car and option.");
        }

        return new HttpResponseMessage(step.Status) { Content = JsonContent.Create(step.Response) };
    }
}
