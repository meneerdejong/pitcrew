using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using PitCrewSharp.Services.PaintBooth;

namespace PitCrewSharp.LinuxApp.PaintBooth;

/// <summary>A read-only, private-origin copy of the embedded demo. It exposes no helper or account API.</summary>
internal sealed class PaintBoothDemoServer : IDisposable
{
    private static readonly object ProcessLock = new();
    private static PaintBoothDemoServer? _processServer;
    private const int HeaderLimit = 16 * 1024;
    private const string Policy = "default-src 'none'; base-uri 'none'; object-src 'none'; frame-src 'none'; " +
        "form-action 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; " +
        "connect-src 'self'; worker-src 'self' blob:; font-src 'self' data:; media-src 'self' blob:";
    private const string DemoOnlyStyle = "<style>#helperRow,#helperHelp,#openGallery,#galleryOverlay,#siteBack,details:has(#galleryAccount){display:none!important}</style>";
    private readonly EmbeddedSite _site;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private int _disposed;
    internal Uri Origin { get; }

    private PaintBoothDemoServer(EmbeddedSite site, TcpListener listener)
    {
        _site = site; _listener = listener;
        Origin = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        _ = AcceptAsync(_stop.Token);
    }

    // A single read-only origin is reserved for the entire process lifetime. AdapterDestroyed precedes
    // asynchronous GTK teardown, so releasing the port at window-close could hand it to another process too early.
    internal static PaintBoothDemoServer ForProcess(Assembly assembly)
    {
        lock (ProcessLock)
        {
            if (_processServer != null) return _processServer;
            var server = Start(assembly);
            _processServer = server;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => server.Dispose();
            return server;
        }
    }

    private static PaintBoothDemoServer Start(Assembly assembly)
    {
        var site = new EmbeddedSite(assembly);
        if (!site.Available) throw new InvalidOperationException("PaintBooth index.html is unavailable.");
        var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        try { listener.Start(); return new PaintBoothDemoServer(site, listener); }
        catch { listener.Stop(); throw; }
    }

    private async Task AcceptAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(cancellation); }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
            _ = ServeAsync(client, cancellation);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken cancellation)
    {
        using (client)
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var stream = client.GetStream();
            var buffer = new byte[HeaderLimit]; var used = 0; var end = -1;
            while (end < 0 && used < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(used), timeout.Token);
                if (n == 0) return;
                used += n;
                end = Encoding.ASCII.GetString(buffer, 0, used).IndexOf("\r\n\r\n", StringComparison.Ordinal);
            }
            if (end < 0) return;
            var lines = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
            var request = lines[0].Split(' ');
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0 || !headers.TryAdd(line[..colon].Trim(), line[(colon + 1)..].Trim())) return;
            }
            if (request.Length != 3 || request[0] != "GET" || request[2] is not ("HTTP/1.1" or "HTTP/1.0") ||
                !headers.TryGetValue("Host", out var host) || !string.Equals(host, Origin.Authority, StringComparison.OrdinalIgnoreCase) ||
                headers.TryGetValue("Origin", out var origin) && origin != Origin.GetLeftPart(UriPartial.Authority) ||
                headers.TryGetValue("Sec-Fetch-Site", out var site) && site is "cross-site" or "same-site" ||
                headers.ContainsKey("Transfer-Encoding") || headers.TryGetValue("Content-Length", out var length) && length != "0") return;
            var path = request[1].Split('?', 2)[0];
            if (!path.StartsWith('/') || path.Contains("..", StringComparison.Ordinal) || path.Contains('%') || path.Contains('\\') || path.Contains("//", StringComparison.Ordinal)) return;
            var file = _site.Get(path == "/" ? "index.html" : path[1..]);
            var data = file?.Data ?? Encoding.UTF8.GetBytes("Not found");
            if (path == "/" && file != null)
            {
                var html = Encoding.UTF8.GetString(data);
                data = Encoding.UTF8.GetBytes(html.Replace("</head>", DemoOnlyStyle + "</head>", StringComparison.OrdinalIgnoreCase));
            }
            var status = file == null ? "404 Not Found" : "200 OK";
            var type = file?.ContentType ?? "text/plain; charset=utf-8";
            var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {data.Length}\r\n" +
                $"Content-Security-Policy: {Policy}\r\nX-Content-Type-Options: nosniff\r\nCross-Origin-Resource-Policy: same-origin\r\n" +
                "Cache-Control: no-store\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(head, timeout.Token);
            await stream.WriteAsync(data, timeout.Token);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel(); _listener.Stop(); _stop.Dispose();
    }
}
