using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using PitCrewSharp.LinuxApp.PaintBooth;

var server = PaintBoothDemoServer.ForProcess(Assembly.GetExecutingAssembly());
using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };
var failures = 0;
void Check(string name, bool passed)
{
    Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {name}");
    if (!passed) failures++;
}
async Task<bool> Rejected(string request)
{
    using var tcp = new TcpClient(); await tcp.ConnectAsync(IPAddress.Loopback, server.Origin.Port);
    await using var stream = tcp.GetStream();
    await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
    var bytes = new byte[512];
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    try { return await stream.ReadAsync(bytes, timeout.Token) == 0; }
    catch (IOException) { return true; }
}
string Request(string target, string headers = "", string method = "GET") =>
    $"{method} {target} HTTP/1.1\r\nHost: {server.Origin.Authority}\r\n{headers}Connection: close\r\n\r\n";
using var home = await client.GetAsync(server.Origin);
var csp = string.Join(' ', home.Headers.GetValues("Content-Security-Policy"));
var html = await home.Content.ReadAsStringAsync();
Check("synthetic_site_and_demo_restrictions", home.StatusCode == HttpStatusCode.OK && html.Contains("Local synthetic painter") && html.Contains("#helperRow"));
Check("csp_blocks_network_frames_and_forms", csp.Contains("default-src 'none'") && csp.Contains("connect-src 'self'") && csp.Contains("frame-src 'none'") && csp.Contains("form-action 'none'"));
Check("synthetic_script_is_served", (await client.GetStringAsync(new Uri(server.Origin, "assets/sample.js"))).Contains("syntheticPainter"));
Check("no_account_or_helper_api", (await client.GetAsync(new Uri(server.Origin, "api/helper"))).StatusCode == HttpStatusCode.NotFound && (await client.GetAsync(new Uri(server.Origin, "api/account"))).StatusCode == HttpStatusCode.NotFound);
Check("foreign_host_rejected", await Rejected("GET / HTTP/1.1\r\nHost: attacker.invalid\r\nConnection: close\r\n\r\n"));
Check("foreign_origin_rejected", await Rejected(Request("/", "Origin: https://attacker.invalid\r\n")));
Check("own_origin_allowed", !await Rejected(Request("/", $"Origin: {server.Origin.GetLeftPart(UriPartial.Authority)}\r\n")));
Check("cross_site_fetch_rejected", await Rejected(Request("/", "Sec-Fetch-Site: cross-site\r\n")));
Check("same_site_other_origin_rejected", await Rejected(Request("/", "Sec-Fetch-Site: same-site\r\n")));
Check("posts_cannot_write", await Rejected(Request("/api/install", $"Origin: {server.Origin.GetLeftPart(UriPartial.Authority)}\r\n", "POST")));
Check("encoded_traversal_rejected", await Rejected(Request("/%2e%2e/account")));
Check("duplicate_host_rejected", await Rejected(Request("/", $"Host: {server.Origin.Authority}\r\n")));
Check("request_body_rejected", await Rejected(Request("/", "Content-Length: 1\r\n")));
Console.WriteLine($"Isolation: {13 - failures} passed, {failures} failed");
return failures == 0 ? 0 : 1;
