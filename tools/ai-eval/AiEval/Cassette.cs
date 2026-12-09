using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>
/// One conversation with the provider, as it went: every request and its answer, in order. Recorded once (a live run or
/// the fake model), then replayed for free: the tools still run on the database and the guard still checks, only the
/// model's answers come from the recording. A request that differs from the recorded one (a prompt or a tool result
/// changed since) still gets the recorded answer, and the run says so ("drift"): that is how a change in PitCrew shows
/// up against the same model answers, a number that is no longer backed for one.
/// </summary>
sealed record Exchange(string Url, string RequestHash, string Request, int Status, string Response);

sealed class Cassette
{
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public List<Exchange> Exchanges { get; set; } = new();

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }

    public static Cassette? Load(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<Cassette>(File.ReadAllText(path)) : null;

    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
}

/// <summary>
/// Between AiChatService and the provider (live, or the fake model): records every exchange of the conversation in
/// progress, and adds up the tokens the provider reports.
/// </summary>
sealed class RecordingHandler : DelegatingHandler
{
    public Cassette Current { get; private set; } = new();
    public int TokensIn { get; private set; }
    public int TokensOut { get; private set; }
    /// <summary>A request carried the number guard's check: the first answer had numbers PitCrew didn't give.</summary>
    public bool NumberCheckAsked { get; private set; }

    public RecordingHandler(HttpMessageHandler inner) : base(inner) { }

    public void Begin(string provider, string model)
    {
        Current = new Cassette { Provider = provider, Model = model };
        TokensIn = TokensOut = 0;
        NumberCheckAsked = false;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
        if (body.Contains("NUMBER CHECK")) NumberCheckAsked = true;
        var response = await base.SendAsync(request, ct);
        string answer = await response.Content.ReadAsStringAsync(ct);
        Current.Exchanges.Add(new Exchange(request.RequestUri!.ToString(), Cassette.Hash(body), body, (int)response.StatusCode, answer));
        var (input, output) = PitCrewSharp.Services.Ai.AiUsage.Read(answer);
        TokensIn += input;
        TokensOut += output;
        return new HttpResponseMessage(response.StatusCode) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
    }
}

/// <summary>Plays a recorded conversation back, answer by answer.</summary>
sealed class ReplayHandler : HttpMessageHandler
{
    private Cassette _cassette = new();
    private int _next;
    public int Drift { get; private set; }
    public bool RanOut { get; private set; }
    public bool NumberCheckAsked { get; private set; }

    public void Begin(Cassette cassette)
    {
        _cassette = cassette;
        _next = 0;
        Drift = 0;
        RanOut = false;
        NumberCheckAsked = false;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
        if (body.Contains("NUMBER CHECK")) NumberCheckAsked = true;
        if (_next >= _cassette.Exchanges.Count)
        {
            // The conversation went further than when it was recorded (a number check that wasn't needed then)
            RanOut = true;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                { Content = new StringContent("""{"error":{"message":"not in the recording: record this conversation again"}}""") };
        }
        var exchange = _cassette.Exchanges[_next++];
        if (exchange.RequestHash != Cassette.Hash(body)) Drift++;
        return new HttpResponseMessage((HttpStatusCode)exchange.Status)
            { Content = new StringContent(exchange.Response, Encoding.UTF8, "application/json") };
    }
}
