using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PitCrewSharp.Services.PaintBooth;

/// <summary>
/// De lokale helper van PaintBooth: een kleine HTTP-server op 127.0.0.1:4590 die de auto's uit de eigen AMS2-installatie
/// van de gebruiker leest en een klaar gemaakte livery in het spel zet. De PaintBooth-webapp (op de PitCrew-website of in de
/// app) praat daar mee.
///
/// Bewust een gewone TcpListener op de loopback en geen HttpListener: die vraagt op Windows om een url-reservering (en dus
/// om beheerdersrechten), zie ook AcProximityServer.
///
/// Omdat deze server bestanden in een spelmap kan schrijven, laat hij alleen browserpagina's van bekende herkomst toe:
///  - alleen verzoeken met een Host van 127.0.0.1 of localhost (tegen DNS-rebinding);
///  - een Origin die niet op de lijst staat krijgt 403, ook bij GET; een POST zonder toegestane Origin ook;
///  - de browser-preflight voor een https-pagina die een lokaal adres aanroept krijgt Access-Control-Allow-Private-Network;
///  - elke auto-id, slot en bestandsnaam wordt gecontroleerd (zie Ams2Library).
/// De API is dezelfde als die van de Node-versie (PAINTBOOTH_PLAN.md, bijlage A), plus /api/helper en /api/setup/keys.
/// </summary>
public sealed class PaintBoothServer : IDisposable
{
    public const int DefaultPort = 4590;
    private const int MaxHeaderBytes = 32 * 1024;
    private const long MaxBodyBytes = 300L * 1024 * 1024;     // drie textures als base64 kunnen ~100 MB worden

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly Regex DevOrigin = new(@"^http://(localhost|127\.0\.0\.1):51[7-9]\d$", RegexOptions.Compiled);

    private readonly Ams2Library _library = new();
    private readonly AcLibrary _ac = new();
    private readonly BngLibrary _bng = new();
    private readonly LmuLibrary _lmu = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cancel;

    /// <summary>Websites die de helper mogen aanroepen (naast de lokale ontwikkelserver).</summary>
    public HashSet<string> AllowedOrigins { get; } = new(StringComparer.Ordinal)
    {
        "https://pit.pitcrewdrive.nl",
        "https://pitcrewdrive.nl",
    };

    /// <summary>
    /// Optioneel: de schilder zelf, geleverd door de losse PaintBooth Helper. Krijgt het pad (zonder query, "index.html" voor "/")
    /// en geeft de bytes en het content-type, of null als het bestand er niet is. In PitCrew is dit null.
    /// </summary>
    public Func<string, (byte[] Data, string ContentType)?>? Site { get; set; }

    public int Port { get; private set; } = DefaultPort;
    public string? LastError { get; private set; }
    public bool IsListening => _listener != null;

    /// <summary>Opent de poort. Doet niets als hij al open is.</summary>
    public bool Start(int port = DefaultPort)
    {
        if (_listener != null) return true;
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            _listener = listener;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _cancel = new CancellationTokenSource();
            LastError = null;
            _ = Task.Run(() => AcceptLoopAsync(listener, _cancel.Token));
            return true;
        }
        catch (SocketException ex)
        {
            LastError = $"Poort {port} is niet beschikbaar ({ex.SocketErrorCode})";
            return false;
        }
    }

    public void Stop()
    {
        _cancel?.Cancel();
        try { _listener?.Stop(); } catch (SocketException) { /* al dicht */ }
        _listener = null;
        _cancel?.Dispose();
        _cancel = null;
    }

    public void Dispose() => Stop();

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(token); }
            catch (Exception ex) when (token.IsCancellationRequested || ex is SocketException or ObjectDisposedException) { return; }
            _ = Task.Run(() => ServeAsync(client, token));
        }
    }

    private sealed record Request(string Method, string Path, Dictionary<string, string> Headers, byte[] Body);

    private async Task ServeAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = client.SendTimeout = 120_000;
                var stream = client.GetStream();
                var req = await ReadRequestAsync(stream, token);
                if (req == null) return;
                await HandleAsync(stream, req, token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // de browser haakte af: gewoon door
            }
            catch (Exception ex)
            {
                AppLog.Sync.Append($"[PaintBooth] onverwachte fout: {ex.Message}{Environment.NewLine}");
            }
        }
    }

    private static async Task<Request?> ReadRequestAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[MaxHeaderBytes];
        int total = 0, headEnd = -1;
        while (headEnd < 0)
        {
            if (total >= buffer.Length) return null;
            int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token);
            if (read <= 0) return null;
            total += read;
            headEnd = IndexOf(buffer, total, "\r\n\r\n");
        }
        var head = Encoding.ASCII.GetString(buffer, 0, headEnd);
        var lines = head.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 2) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int c = line.IndexOf(':');
            if (c > 0) headers[line[..c].Trim()] = line[(c + 1)..].Trim();
        }
        long length = headers.TryGetValue("Content-Length", out var cl) && long.TryParse(cl, out var l) ? l : 0;
        if (headers.ContainsKey("Transfer-Encoding") || length < 0 || length > MaxBodyBytes)
            return new Request(first[0], "!bad", headers, []);
        var body = new byte[length];
        int have = Math.Min(total - (headEnd + 4), (int)Math.Min(length, int.MaxValue));
        if (have > 0) Buffer.BlockCopy(buffer, headEnd + 4, body, 0, have);
        while (have < length)
        {
            int read = await stream.ReadAsync(body.AsMemory(have, (int)Math.Min(length - have, 1 << 20)), token);
            if (read <= 0) return null;
            have += read;
        }
        return new Request(first[0].ToUpperInvariant(), first[1], headers, body);
    }

    private static int IndexOf(byte[] data, int length, string needle)
    {
        var n = Encoding.ASCII.GetBytes(needle);
        for (int i = 0; i <= length - n.Length; i++)
        {
            int j = 0;
            while (j < n.Length && data[i + j] == n[j]) j++;
            if (j == n.Length) return i;
        }
        return -1;
    }

    // De eigen adressen tellen ook mee: de schilder die de helper zelf serveert stuurt bij een POST 'Origin: http://127.0.0.1:<poort>'.
    private bool OriginAllowed(string origin) =>
        AllowedOrigins.Contains(origin) || DevOrigin.IsMatch(origin)
        || (Site != null && (origin == $"http://127.0.0.1:{Port}" || origin == $"http://localhost:{Port}"));

    private bool HostAllowed(string? host) =>
        host != null && (host.Equals($"127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase) || host.Equals($"localhost:{Port}", StringComparison.OrdinalIgnoreCase));

    private async Task HandleAsync(NetworkStream stream, Request req, CancellationToken token)
    {
        req.Headers.TryGetValue("Origin", out var origin);
        var cors = new List<(string, string)>();
        if (!HostAllowed(req.Headers.GetValueOrDefault("Host")))
        { await SendJsonAsync(stream, 403, new { error = "Unknown host.", code = "FORBIDDEN" }, cors, token); return; }
        if (origin != null)
        {
            if (!OriginAllowed(origin))
            { await SendJsonAsync(stream, 403, new { error = "This website is not allowed to use the PaintBooth helper.", code = "FORBIDDEN" }, cors, token); return; }
            cors.Add(("Access-Control-Allow-Origin", origin));
            cors.Add(("Vary", "Origin"));
        }
        else if (req.Headers.GetValueOrDefault("Sec-Fetch-Site") is "cross-site" or "same-site")
        { await SendJsonAsync(stream, 403, new { error = "No origin given.", code = "FORBIDDEN" }, cors, token); return; }

        if (req.Method == "OPTIONS")
        {
            if (origin == null) { await SendJsonAsync(stream, 403, new { error = "No origin given.", code = "FORBIDDEN" }, cors, token); return; }
            cors.Add(("Access-Control-Allow-Methods", "GET, POST, OPTIONS"));
            cors.Add(("Access-Control-Allow-Headers", "Content-Type"));
            cors.Add(("Access-Control-Allow-Private-Network", "true"));
            cors.Add(("Access-Control-Max-Age", "600"));
            await SendAsync(stream, 204, "text/plain", [], cors, token);
            return;
        }
        if (req.Path == "!bad") { await SendJsonAsync(stream, 400, new { error = "Invalid request.", code = "BAD_REQUEST" }, cors, token); return; }
        if (req.Method == "POST" && origin == null)
        { await SendJsonAsync(stream, 403, new { error = "A POST without an origin is not accepted.", code = "FORBIDDEN" }, cors, token); return; }

        var url = req.Path.Split('?')[0];
        try
        {
            if (Site != null && req.Method == "GET" && !url.StartsWith("/api/", StringComparison.Ordinal))
            {
                var key = url == "/" ? "index.html" : url.TrimStart('/');
                var file = key.Contains("..") || key.Contains('\\') ? null : Site(key);
                if (file is { } f) await SendAsync(stream, 200, f.ContentType, f.Data, cors, token);
                else await SendAsync(stream, 404, "text/plain", Encoding.UTF8.GetBytes("Not found"), cors, token);
                return;
            }
            await RouteAsync(stream, req, url, cors, token);
        }
        catch (PaintBoothException ex)
        {
            var status = ex.Code is "UNKNOWN_CAR" or "NO_AMS2" or "NO_GAME" ? 404 : 500;
            await SendJsonAsync(stream, status, new { error = ex.Message, code = ex.Code }, cors, token);
        }
        catch (Exception ex) when (ex is not (IOException or SocketException or OperationCanceledException or ObjectDisposedException))
        {
            AppLog.Sync.Append($"[PaintBooth] {url}: {ex.Message}{Environment.NewLine}");
            await SendJsonAsync(stream, 500, new { error = ex.Message, code = "ERROR" }, cors, token);
        }
    }

    private async Task RouteAsync(NetworkStream stream, Request req, string url, List<(string, string)> cors, CancellationToken token)
    {
        if (url == "/api/helper" && req.Method == "GET")
        {
            await SendJsonAsync(stream, 200, new
            {
                name = "PitCrew PaintBooth helper",
                version = typeof(PaintBoothServer).Assembly.GetName().Version?.ToString(3) ?? "0",
                game = "ams2", port = Port, keysReady = PakKeys.Ready,
                games = new { ams2 = new { found = _library.FindAms2Dir() != null }, ac = new { found = _ac.FindAcDir() != null }, beamng = new { found = _bng.FindBngDir() != null }, lmu = new { found = _lmu.FindLmuDir() != null } },
            }, cors, token);
            return;
        }
        if (url.StartsWith("/api/ac/", StringComparison.Ordinal))
        {
            await AcRouteAsync(stream, req, url, cors, token);
            return;
        }
        if (url.StartsWith("/api/bng/", StringComparison.Ordinal))
        {
            await BngRouteAsync(stream, req, url, cors, token);
            return;
        }
        if (url.StartsWith("/api/lmu/", StringComparison.Ordinal))
        {
            await LmuRouteAsync(stream, req, url, cors, token);
            return;
        }
        if (url == "/api/library" && req.Method == "GET")
        {
            var dir = _library.FindAms2Dir();
            var body = new JsonObject
            {
                ["found"] = dir != null, ["dir"] = dir, ["keysReady"] = PakKeys.Ready,
                ["cars"] = dir == null ? new JsonArray() : new JsonArray(_library.ListCars(dir)
                    .Select(c => (JsonNode?)new JsonObject { ["id"] = c.Id, ["name"] = c.Name, ["folder"] = c.Folder, ["available"] = c.Available }).ToArray()),
            };
            await SendAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes(body.ToJsonString()), cors, token);
            return;
        }
        if (url == "/api/library/dir" && req.Method == "POST")
        {
            var dir = JsonNode.Parse(req.Body)?["dir"]?.GetValue<string>() ?? "";
            await SendJsonAsync(stream, 200, new { ok = true, dir = _library.SetAms2Dir(dir) }, cors, token);
            return;
        }
        if (url == "/api/setup/keys" && req.Method == "POST")
        {
            var count = await PakKeys.DownloadAsync(Http, token);
            await SendJsonAsync(stream, 200, new { ok = true, count }, cors, token);
            return;
        }

        var inst = Regex.Match(url, "^/api/car/([a-z0-9_-]+)/install$");
        if (inst.Success && req.Method == "POST")
        {
            var dir = _library.FindAms2Dir() ?? throw new PaintBoothException("Automobilista 2 folder not found.", "NO_AMS2");
            var payload = JsonSerializer.Deserialize<Ams2Library.InstallRequest>(req.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new PaintBoothException("Empty request.", "BAD_REQUEST");
            await SendAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes(_library.InstallLivery(dir, inst.Groups[1].Value, payload).ToJsonString()), cors, token);
            return;
        }
        if (req.Method != "GET") { await SendJsonAsync(stream, 404, new { error = "Unknown API route", code = "NOT_FOUND" }, cors, token); return; }

        var lv = Regex.Match(url, "^/api/car/([a-z0-9_-]+)/livery/([0-9]+)$");
        if (lv.Success)
        {
            var dir = _library.FindAms2Dir() ?? throw new PaintBoothException("Automobilista 2 folder not found.", "NO_AMS2");
            await SendAsync(stream, 200, "application/octet-stream", await _library.GetSlotTextureAsync(dir, lv.Groups[1].Value, lv.Groups[2].Value), cors, token);
            return;
        }
        var ov = Regex.Match(url, "^/api/car/([a-z0-9_-]+)/overrides$");
        if (ov.Success)
        {
            var dir = _library.FindAms2Dir() ?? throw new PaintBoothException("Automobilista 2 folder not found.", "NO_AMS2");
            var arr = new JsonArray(_library.GetOverrides(dir, ov.Groups[1].Value).Select(o => (JsonNode?)o).ToArray());
            await SendAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes(arr.ToJsonString()), cors, token);
            return;
        }
        var tx = Regex.Match(url, "^/api/car/([a-z0-9_-]+)/tex/([A-Za-z_]+)$");
        if (tx.Success)
        {
            var dir = _library.FindAms2Dir() ?? throw new PaintBoothException("Automobilista 2 folder not found.", "NO_AMS2");
            await SendAsync(stream, 200, "application/octet-stream", await _library.GetCarTextureAsync(dir, tx.Groups[1].Value, tx.Groups[2].Value.ToUpperInvariant()), cors, token);
            return;
        }
        var car = Regex.Match(url, @"^/api/car/([a-z0-9_-]+?)(/info|\.glb)$");
        if (car.Success)
        {
            var dir = _library.FindAms2Dir() ?? throw new PaintBoothException("Automobilista 2 folder not found.", "NO_AMS2");
            var (glbPath, info) = await _library.BuildCarAsync(dir, car.Groups[1].Value);
            if (car.Groups[2].Value == "/info")
                await SendAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes(info.ToJsonString()), cors, token);
            else
                await SendAsync(stream, 200, "model/gltf-binary", await File.ReadAllBytesAsync(glbPath, token), cors, token);
            return;
        }
        await SendJsonAsync(stream, 404, new { error = "Unknown API route", code = "NOT_FOUND" }, cors, token);
    }

    /// <summary>Le Mans Ultimate: /api/lmu/... (zie LmuLibrary).</summary>
    private async Task LmuRouteAsync(NetworkStream stream, Request req, string url, List<(string, string)> cors, CancellationToken token)
    {
        var dir = _lmu.FindLmuDir();
        if (url == "/api/lmu/library" && req.Method == "GET")
        {
            var body = new JsonObject
            {
                ["found"] = dir != null, ["dir"] = dir,
                ["cars"] = dir == null ? new JsonArray() : new JsonArray(_lmu.ListCars(dir)
                    .Select(c => (JsonNode?)new JsonObject { ["id"] = c.Id, ["name"] = c.Name, ["folder"] = c.Folder, ["available"] = c.Available }).ToArray()),
            };
            await SendAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes(body.ToJsonString()), cors, token);
            return;
        }
        if (url == "/api/lmu/library/dir" && req.Method == "POST")
        {
            var d = JsonNode.Parse(req.Body)?["dir"]?.GetValue<string>() ?? "";
            await SendJsonAsync(stream, 200, new { ok = true, dir = _lmu.SetLmuDir(d) }, cors, token);
            return;
        }
        var lmuDir = dir ?? throw new PaintBoothException("Le Mans Ultimate folder not found.", "NO_GAME");
        var inst = Regex.Match(url, "^/api/lmu/car/([a-z0-9_]+)/install$");
        if (inst.Success && req.Method == "POST")
        {
            var payload = JsonSerializer.Deserialize<LmuLibrary.InstallRequest>(req.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new PaintBoothException("Empty request.", "BAD_REQUEST");
            await SendAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes(_lmu.Install(lmuDir, payload).ToJsonString()), cors, token);
            return;
        }
        var tpl = Regex.Match(url, "^/api/lmu/car/([a-z0-9_]+)/template$");
        if (tpl.Success && req.Method == "GET")
        {
            await SendAsync(stream, 200, "application/octet-stream", await File.ReadAllBytesAsync(_lmu.TemplatePath(lmuDir, tpl.Groups[1].Value), token), cors, token);
            return;
        }
        await SendJsonAsync(stream, 404, new { error = "Unknown API route", code = "NOT_FOUND" }, cors, token);
    }

    /// <summary>BeamNG.drive: /api/bng/... (zie BngLibrary).</summary>
    private async Task BngRouteAsync(NetworkStream stream, Request req, string url, List<(string, string)> cors, CancellationToken token)
    {
        var dir = _bng.FindBngDir();
        var query = req.Path.Contains('?') ? System.Web.HttpUtility.ParseQueryString(req.Path[(req.Path.IndexOf('?') + 1)..]) : null;
        var tex = query?["tex"];
        if (url == "/api/bng/library" && req.Method == "GET")
        {
            var body = new JsonObject
            {
                ["found"] = dir != null, ["dir"] = dir, ["userDir"] = BngLibrary.UserDir(),
                ["cars"] = dir == null ? new JsonArray() : new JsonArray(_bng.ListCars(dir)
                    .Select(c => (JsonNode?)new JsonObject { ["id"] = c.Id, ["name"] = c.Name, ["folder"] = c.Folder, ["available"] = c.Available }).ToArray()),
            };
            await SendAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes(body.ToJsonString()), cors, token);
            return;
        }
        if (url == "/api/bng/library/dir" && req.Method == "POST")
        {
            var d = JsonNode.Parse(req.Body)?["dir"]?.GetValue<string>() ?? "";
            await SendJsonAsync(stream, 200, new { ok = true, dir = _bng.SetBngDir(d) }, cors, token);
            return;
        }
        var bngDir = dir ?? throw new PaintBoothException("BeamNG.drive folder not found.", "NO_GAME");
        var inst = Regex.Match(url, "^/api/bng/car/([a-z0-9_.-]+)/install$");
        if (inst.Success && req.Method == "POST")
        {
            var payload = JsonSerializer.Deserialize<BngLibrary.InstallRequest>(req.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new PaintBoothException("Empty request.", "BAD_REQUEST");
            await SendAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes(_bng.InstallSkin(bngDir, inst.Groups[1].Value, payload).ToJsonString()), cors, token);
            return;
        }
        if (req.Method != "GET") { await SendJsonAsync(stream, 404, new { error = "Unknown API route", code = "NOT_FOUND" }, cors, token); return; }
        var car = Regex.Match(url, @"^/api/bng/car/([a-z0-9_.-]+?)(/info|\.glb)$");
        if (car.Success)
        {
            var (glbPath, info) = await _bng.BuildCarAsync(bngDir, car.Groups[1].Value, string.IsNullOrEmpty(tex) ? null : tex, token);
            if (car.Groups[2].Value == "/info")
                await SendAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes(info.ToJsonString()), cors, token);
            else
                await SendAsync(stream, 200, "model/gltf-binary", await File.ReadAllBytesAsync(glbPath, token), cors, token);
            return;
        }
        await SendJsonAsync(stream, 404, new { error = "Unknown API route", code = "NOT_FOUND" }, cors, token);
    }

    /// <summary>Assetto Corsa: /api/ac/... (zie AcLibrary).</summary>
    private async Task AcRouteAsync(NetworkStream stream, Request req, string url, List<(string, string)> cors, CancellationToken token)
    {
        var dir = _ac.FindAcDir();
        var query = req.Path.Contains('?') ? System.Web.HttpUtility.ParseQueryString(req.Path[(req.Path.IndexOf('?') + 1)..]) : null;
        var tex = query?["tex"];

        if (url == "/api/ac/library" && req.Method == "GET")
        {
            var body = new JsonObject
            {
                ["found"] = dir != null, ["dir"] = dir,
                ["cars"] = dir == null ? new JsonArray() : new JsonArray(_ac.ListCars(dir)
                    .Select(c => (JsonNode?)new JsonObject { ["id"] = c.Id, ["name"] = c.Name, ["folder"] = c.Folder, ["available"] = c.Available }).ToArray()),
            };
            await SendAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes(body.ToJsonString()), cors, token);
            return;
        }
        if (url == "/api/ac/library/dir" && req.Method == "POST")
        {
            var d = JsonNode.Parse(req.Body)?["dir"]?.GetValue<string>() ?? "";
            await SendJsonAsync(stream, 200, new { ok = true, dir = _ac.SetAcDir(d) }, cors, token);
            return;
        }
        var acDir = dir ?? throw new PaintBoothException("Assetto Corsa folder not found.", "NO_GAME");

        var inst = Regex.Match(url, "^/api/ac/car/([a-z0-9_.-]+)/install$");
        if (inst.Success && req.Method == "POST")
        {
            var payload = JsonSerializer.Deserialize<AcLibrary.InstallRequest>(req.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new PaintBoothException("Empty request.", "BAD_REQUEST");
            await SendAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes(_ac.InstallSkin(acDir, inst.Groups[1].Value, payload).ToJsonString()), cors, token);
            return;
        }
        if (req.Method != "GET") { await SendJsonAsync(stream, 404, new { error = "Unknown API route", code = "NOT_FOUND" }, cors, token); return; }

        var tx = Regex.Match(url, @"(?i)^/api/ac/car/([a-z0-9_.-]+)/texture/([^/\\:*?""<>|]+\.dds)$");
        if (tx.Success)
        {
            var bytes = _ac.DefaultTexture(acDir, tx.Groups[1].Value, Uri.UnescapeDataString(tx.Groups[2].Value))
                ?? throw new PaintBoothException("Default texture not found.", "NO_TEXTURE");
            await SendAsync(stream, 200, "application/octet-stream", bytes, cors, token);
            return;
        }
        var car = Regex.Match(url, @"^/api/ac/car/([a-z0-9_.-]+?)(/info|\.glb)$");
        if (car.Success)
        {
            var (glbPath, info) = await _ac.BuildCarAsync(acDir, car.Groups[1].Value, string.IsNullOrEmpty(tex) ? null : tex, token);
            if (car.Groups[2].Value == "/info")
                await SendAsync(stream, 200, "application/json", Encoding.UTF8.GetBytes(info.ToJsonString()), cors, token);
            else
                await SendAsync(stream, 200, "model/gltf-binary", await File.ReadAllBytesAsync(glbPath, token), cors, token);
            return;
        }
        await SendJsonAsync(stream, 404, new { error = "Unknown API route", code = "NOT_FOUND" }, cors, token);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static Task SendJsonAsync(NetworkStream stream, int status, object body, List<(string, string)> extra, CancellationToken token) =>
        SendAsync(stream, status, "application/json", JsonSerializer.SerializeToUtf8Bytes(body, JsonOptions), extra, token);

    private static async Task SendAsync(NetworkStream stream, int status, string contentType, byte[] body, List<(string, string)> extra, CancellationToken token)
    {
        var reason = status switch { 200 => "OK", 204 => "No Content", 400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found", _ => "Error" };
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {status} {reason}\r\n");
        sb.Append($"Content-Type: {contentType}\r\nContent-Length: {body.Length}\r\n");
        sb.Append("Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n");
        foreach (var (k, v) in extra) sb.Append($"{k}: {v}\r\n");
        sb.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), token);
        if (body.Length > 0) await stream.WriteAsync(body, token);
        await stream.FlushAsync(token);
    }
}
