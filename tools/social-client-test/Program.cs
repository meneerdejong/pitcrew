// Exercise team creation against a local fake HTTP server, never the live API.
using System.Net;
using System.Net.Sockets;
using System.Text;
using PitCrewSharp.Services;

async Task<string> CreateWithResponse(int status, string body)
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    try
    {
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var respond = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync();
            using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var request = await reader.ReadLineAsync();
            if (request != "POST /api/teams HTTP/1.1") throw new Exception("Unexpected request: " + request);
            int length = 0;
            string? line;
            while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line[15..].Trim());
            var content = new char[length];
            await reader.ReadBlockAsync(content, 0, content.Length);
            var payload = Encoding.UTF8.GetBytes(body);
            var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Test\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers);
            await stream.WriteAsync(payload);
        });
        var client = new SocialClient(() => $"http://127.0.0.1:{port}", () => null);
        var result = await client.CreateTeamAsync("Test", "");
        await respond;
        return result;
    }
    finally { listener.Stop(); }
}

var cases = new[]
{
    (200, "{}", ""),
    (409, "{\"error\":\"name_taken\"}", "name_taken"),
    (500, "{}", "failed"),
    (403, "", "failed"),
    (500, "{\"error\":\"\"}", "failed"),
    (500, "not json", "failed"),
};
foreach (var (status, body, expected) in cases)
{
    var actual = await CreateWithResponse(status, body);
    if (actual != expected) throw new Exception($"HTTP {status}, body {body}: expected '{expected}', got '{actual}'");
    Console.WriteLine($"PASS HTTP {status}: {body}");
}
