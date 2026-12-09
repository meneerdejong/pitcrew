using System.Net.Sockets;
using System.Text;
using PitCrewSharp.Services.PaintBooth;

var mode = args.Length > 0 ? args[0] : "serve";

if (mode == "serve")
{
    var port = args.Length > 1 && int.TryParse(args[1], out var p) ? p : PaintBoothServer.DefaultPort;
    using var server = new PaintBoothServer();
    if (!server.Start(port)) { Console.Error.WriteLine(server.LastError); return 1; }
    Console.WriteLine($"PaintBooth-helper luistert op http://127.0.0.1:{server.Port}/  (Ctrl+C om te stoppen)");
    await Task.Delay(Timeout.Infinite);
    return 0;
}

if (mode == "selftest")
{
    int failures = 0;
    void Check(string what, bool ok, string detail = "") { Console.WriteLine($"{(ok ? "OK  " : "FOUT")} {what} {detail}"); if (!ok) failures++; }

    // 1. de vaste xor-waarde in de mesh-sleutel: dezelfde als in meb.js (0x6ed5dead)
    Check("BASE_XOR gelijk aan meb.js", Ams2Meb.BaseXorValue == 0x6ed5dead, $"({Ams2Meb.BaseXorValue:x})");

    // 2. RC4: bekende testvector (RFC 6229-achtig: sleutel "Key", tekst "Plaintext")
    var rc4 = typeof(Ams2Pak).Assembly.GetType("PitCrewSharp.Services.PaintBooth.PakCrypto")!.GetMethod("Rc4")!;
    var ct = (byte[])rc4.Invoke(null, [Encoding.ASCII.GetBytes("Key"), Encoding.ASCII.GetBytes("Plaintext")])!;
    Check("RC4 testvector", Convert.ToHexString(ct) == "BBF316E8D940AF0AD3", Convert.ToHexString(ct));

    // 3. de HTTP-beveiliging: een server op een vrije poort, met verzoeken die geweigerd moeten worden
    using var server = new PaintBoothServer();
    if (!server.Start(0)) { Console.Error.WriteLine(server.LastError); return 1; }
    async Task<(int Status, string Headers, string Body)> Raw(string request)
    {
        using var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", server.Port);
        var s = c.GetStream();
        await s.WriteAsync(Encoding.ASCII.GetBytes(request));
        var ms = new MemoryStream();
        await s.CopyToAsync(ms);
        var text = Encoding.UTF8.GetString(ms.ToArray());
        var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var head = split >= 0 ? text[..split] : text;
        return (int.Parse(head.Split(' ')[1]), head, split >= 0 ? text[(split + 4)..] : "");
    }
    string Req(string method, string path, string host, string? origin = null, string? body = null) =>
        $"{method} {path} HTTP/1.1\r\nHost: {host}\r\n" + (origin != null ? $"Origin: {origin}\r\n" : "")
        + (body != null ? $"Content-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" : "") + "\r\n" + body;
    var good = $"127.0.0.1:{server.Port}";

    var r = await Raw(Req("GET", "/api/helper", good));
    Check("GET /api/helper zonder Origin", r.Status == 200 && r.Body.Contains("PitCrew PaintBooth helper"), r.Body);
    r = await Raw(Req("GET", "/api/helper", "evil.example:80"));
    Check("vreemde Host geweigerd (DNS-rebinding)", r.Status == 403);
    r = await Raw(Req("GET", "/api/helper", good, "https://evil.example"));
    Check("vreemde Origin geweigerd", r.Status == 403);
    r = await Raw(Req("GET", "/api/helper", good, "https://pit.pitcrewdrive.nl"));
    Check("toegestane Origin: CORS-koppen", r.Status == 200 && r.Headers.Contains("Access-Control-Allow-Origin: https://pit.pitcrewdrive.nl"));
    r = await Raw(Req("OPTIONS", "/api/library", good, "https://pit.pitcrewdrive.nl"));
    Check("preflight met Private-Network-koptekst", r.Status == 204 && r.Headers.Contains("Access-Control-Allow-Private-Network: true"));
    r = await Raw(Req("OPTIONS", "/api/library", good, "https://evil.example"));
    Check("preflight van vreemde Origin geweigerd", r.Status == 403);
    r = await Raw(Req("POST", "/api/car/x/install", good, null, "{}"));
    Check("POST zonder Origin geweigerd", r.Status == 403);
    r = await Raw(Req("POST", "/api/library/dir", good, "https://evil.example", "{\"dir\":\"C:\\\\\"}"));
    Check("POST van vreemde Origin geweigerd", r.Status == 403);
    r = await Raw(Req("GET", "/api/car/..%2f..%2fwindows/info", good));
    Check("pad-truc geeft 404", r.Status == 404, r.Body);
    r = await Raw(Req("GET", "/api/nope", good));
    Check("onbekende route geeft 404", r.Status == 404);

    Console.WriteLine(failures == 0 ? "Alles in orde." : $"{failures} controle(s) mislukt.");
    return failures == 0 ? 0 : 1;
}

Console.Error.WriteLine("Gebruik: serve [poort] | selftest");
return 2;
