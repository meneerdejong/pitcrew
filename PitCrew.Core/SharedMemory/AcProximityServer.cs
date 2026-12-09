using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Drift;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// Ontvangt ruimte rond de auto en optionele, afzonderlijk gelabelde CSP-wiel- en
/// oppervlakobservaties (PitCrew.Services/Integrations/AssettoCorsa/pitcrew.lua).
/// De basisframegegevens blijven uit het gedeelde geheugen van AC komen.
///
/// Waarom een WebSocket en geen UDP zoals bij BeamNG: een CSP-app mag geen socket
/// openen, alleen web.socket gebruiken. Daarom luistert PitCrew hier zelf, op
/// 127.0.0.1:4581 en nergens anders.
///
/// Bewust geen HttpListener: die vraagt op Windows om een url-reservering (en dus om
/// beheerdersrechten) voordat je mag luisteren. Een gewone TcpListener mag dat wel, en
/// de WebSocket-handdruk is één hash; het inpakken van de berichten doet .NET daarna
/// met WebSocket.CreateFromStream.
/// </summary>
public sealed class AcProximityServer : IProximitySource, IDisposable
{
    public const int Port = 4581;

    // Vaste sleutel uit de WebSocket-standaard (RFC 6455).
    private const string HandshakeGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    // Zonder bericht binnen deze tijd weten we het niet meer: dan liever niets dan oud nieuws.
    private const int StaleMs = 500;

    /// <summary>Wat de app in AC terugkrijgt zodra de verbinding staat.</summary>
    public const string GreetingText = "{\"m\":\"PITCREW\"}";

    private static readonly ReadOnlyMemory<byte> Greeting = Encoding.UTF8.GetBytes(GreetingText);

    private readonly object _gate = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cancel;
    private DriftProximity _latest = DriftProximity.None;
    private long _latestAt;
    private TrackLimitTelemetry? _trackLimits;
    private long _trackLimitsAt;
    private AcReplayFieldSnapshot? _replayField;
    private long _replayFieldAt;
    // The field while driving comes with every second message: kept until the next one, with the moment it came in
    private AcLiveFieldSnapshot? _liveField;
    private long _liveFieldAt, _liveFieldStamp;
    private long _connectionCounter;
    private long _activeConnection;

    /// <summary>Aantal berichten sinds het openen van de poort.</summary>
    public long MessagesReceived { get; private set; }

    /// <summary>Waarom er niet geluisterd kan worden (poort bezet), voor een hint in de app.</summary>
    public string? LastError { get; private set; }

    public bool IsListening => _listener != null;

    /// <summary>True zolang er verse berichten binnenkomen.</summary>
    public bool IsConnected
    {
        get
        {
            lock (_gate) return Environment.TickCount64 - _latestAt < StaleMs;
        }
    }

    public DriftProximity Proximity
    {
        get
        {
            lock (_gate)
                return Environment.TickCount64 - _latestAt < StaleMs ? _latest : DriftProximity.None;
        }
    }

    /// <summary>Fresh CSP observations. Use TryGetTrackLimits to bind them to an AC frame.</summary>
    public TrackLimitTelemetry? TrackLimits
    {
        get
        {
            lock (_gate)
                return HasFreshTrackLimits() ? AcTrackLimitMessage.Copy(_trackLimits!) : null;
        }
    }

    /// <summary>Native AC IDs, trimmed and case-insensitive; no display-name or fuzzy matching.</summary>
    public bool TryGetTrackLimits(string trackId, string? layoutId, string carId, out TrackLimitTelemetry? snapshot)
    {
        snapshot = null;
        if (string.IsNullOrWhiteSpace(trackId) || layoutId == null || string.IsNullOrWhiteSpace(carId))
            return false;
        lock (_gate)
        {
            if (!HasFreshTrackLimits() || !SameId(trackId, _trackLimits!.TrackId)
                || !SameId(layoutId, _trackLimits.LayoutId) || !SameId(carId, _trackLimits.CarId))
                return false;
            snapshot = AcTrackLimitMessage.Copy(_trackLimits);
            return true;
        }
    }

    private bool HasFreshTrackLimits() => _trackLimits != null
        && Environment.TickCount64 - _trackLimitsAt is >= 0 and < StaleMs;

    private static bool SameId(string a, string b) => string.Equals(
        AcTrackLimitMessage.NormalizeId(a), AcTrackLimitMessage.NormalizeId(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Only fresh, explicitly replay-labelled CSP fields from this native track/layout can enrich a replay.</summary>
    public bool TryEnrichReplay(TelemetryData frame)
    {
        lock (_gate)
            return _replayField != null && Environment.TickCount64 - _replayFieldAt is >= 0 and < StaleMs
                && AcReplayFieldMessage.TryApply(_replayField, frame);
    }

    /// <summary>
    /// The other cars while the player drives (PCA1-LF1), for the spotter, the glow, the gaps and Fred: Assetto Corsa's own
    /// shared memory has the player's car only. Only a fresh field of this track, laid down around the frame's own position.
    /// </summary>
    public bool TryEnrichLive(TelemetryData frame)
    {
        lock (_gate)
            return _liveField != null && Environment.TickCount64 - _liveFieldAt is >= 0 and < StaleMs
                && AcLiveFieldMessage.TryApply(_liveField, frame,
                    (float)((System.Diagnostics.Stopwatch.GetTimestamp() - _liveFieldStamp) / (double)System.Diagnostics.Stopwatch.Frequency));
    }

    /// <summary>How many cars the last fresh live field held (0: none), for the log.</summary>
    public int LiveFieldCars
    {
        get { lock (_gate) return _liveField != null && Environment.TickCount64 - _liveFieldAt is >= 0 and < StaleMs ? _liveField.Cars.Count : 0; }
    }

    private void UpdateTrackLimits(TrackLimitTelemetry? data)
    {
        if (data == null)
        {
            _trackLimits = null;
            _trackLimitsAt = 0;
            return;
        }
        if (_trackLimits != null && SameId(data.TrackId, _trackLimits.TrackId)
            && SameId(data.LayoutId, _trackLimits.LayoutId) && SameId(data.CarId, _trackLimits.CarId))
        {
            // Repeated records must not keep a stalled physics state fresh.
            if (data.SourceTimeSeconds == _trackLimits.SourceTimeSeconds) return;
            if (data.SourceTimeSeconds < _trackLimits.SourceTimeSeconds
                || data.SourceSequence <= _trackLimits.SourceSequence)
            {
                _trackLimits = null;
                _trackLimitsAt = 0;
                return;
            }
        }
        _trackLimits = data;
        _trackLimitsAt = Environment.TickCount64;
    }

    /// <summary>Opent de poort. Doet niets als hij al open is.</summary>
    public bool Start()
    {
        if (_listener != null) return true;
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, Port);
            listener.Start();
            _listener = listener;
            _cancel = new CancellationTokenSource();
            LastError = null;
            _ = Task.Run(() => AcceptLoopAsync(listener, _cancel.Token));
            return true;
        }
        catch (SocketException ex)
        {
            LastError = $"Poort {Port} is niet beschikbaar ({ex.SocketErrorCode})";
            Debug.WriteLine($"[AC] {LastError}");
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
        lock (_gate)
        {
            _latest = DriftProximity.None;
            _latestAt = 0;
            _trackLimits = null;
            _trackLimitsAt = 0;
            _activeConnection = 0;
            _replayField = null; _replayFieldAt = 0; _liveField = null; _liveFieldAt = 0;
        }
    }

    public void Dispose() => Stop();

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                return;
            }
            // Per verbinding een eigen taak: AC verbindt opnieuw na een herstart van het
            // spel, en een blijven hangende oude verbinding mag de nieuwe niet blokkeren.
            _ = Task.Run(() => ServeAsync(client, token));
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken token)
    {
        long connection = 0;
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                var key = await ReadHandshakeKeyAsync(stream, token);
                if (key == null) return;

                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + HandshakeGuid)));
                var response = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 101 Switching Protocols\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    $"Sec-WebSocket-Accept: {accept}\r\n\r\n");
                await stream.WriteAsync(response, token);

                using var socket = WebSocket.CreateFromStream(
                    stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(30));

                // Eén keer hallo zeggen. De app in AC weet daardoor echt of de verbinding
                // staat: web.socket() geeft meteen een object terug, ook als er niemand
                // luistert, dus zonder dit zou het venster altijd "verbonden" melden.
                await socket.SendAsync(Greeting, WebSocketMessageType.Text, true, token);
                connection = Interlocked.Increment(ref _connectionCounter);
                lock (_gate)
                {
                    _activeConnection = connection;
                    _trackLimits = null;
                    _trackLimitsAt = 0;
                    _replayField = null; _replayFieldAt = 0; _liveField = null; _liveFieldAt = 0;
                }
                await ReceiveLoopAsync(socket, connection, token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or WebSocketException
                                          or OperationCanceledException or ObjectDisposedException)
            {
                // Spel dicht, venster weg, netwerkhik: gewoon wachten op de volgende verbinding.
            }
            finally
            {
                lock (_gate)
                    if (_activeConnection == connection)
                    {
                        _trackLimits = null;
                        _trackLimitsAt = 0;
                        _replayField = null; _replayFieldAt = 0; _liveField = null; _liveFieldAt = 0;
                    }
            }
        }
    }

    /// <summary>Leest de HTTP-upgrade en geeft de Sec-WebSocket-Key terug.</summary>
    private static async Task<string?> ReadHandshakeKeyAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[2048];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token);
            if (read <= 0) return null;
            total += read;
            var text = Encoding.ASCII.GetString(buffer, 0, total);
            if (!text.Contains("\r\n\r\n")) continue;

            foreach (var line in text.Split("\r\n"))
            {
                if (!line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)) continue;
                return line.Split(':', 2)[1].Trim();
            }
            return null; // wel een compleet verzoek, maar geen WebSocket
        }
        return null;
    }

    private async Task ReceiveLoopAsync(WebSocket socket, long connection, CancellationToken token)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(buffer, token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, token);
                return;
            }
            if (result.MessageType != WebSocketMessageType.Text) return;
            if (message.Length + result.Count > 65536) return;
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;

            if (TryParse(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length), out var proximity, out var trackLimits, out var replayField, out var liveField))
            {
                lock (_gate)
                {
                    if (_activeConnection != connection) return;
                    _latest = proximity;
                    _latestAt = Environment.TickCount64;
                    UpdateTrackLimits(trackLimits);
                    _replayField = replayField;
                    _replayFieldAt = replayField != null ? Environment.TickCount64 : 0;
                    if (replayField != null) { _liveField = null; _liveFieldAt = 0; }
                    else if (liveField != null)
                    {
                        _liveField = liveField;
                        _liveFieldAt = Environment.TickCount64;
                        _liveFieldStamp = System.Diagnostics.Stopwatch.GetTimestamp();
                    }
                    MessagesReceived++;
                }
            }
            message.SetLength(0);
        }
    }

    /// <summary>Leest één "PCA1"-bericht. Alles wat niet klopt wordt genegeerd.</summary>
    public static bool TryParse(string json, out DriftProximity proximity)
        => TryParse(json, out proximity, out _);

    /// <summary>Old PCA1 messages remain valid; an absent/invalid extension stays null.</summary>
    public static bool TryParse(string json, out DriftProximity proximity, out TrackLimitTelemetry? trackLimits)
        => TryParse(json, out proximity, out trackLimits, out _);

    /// <summary>Replay-field errors only disable that optional extension, preserving the legacy PCA1/TL1 channel.</summary>
    public static bool TryParse(string json, out DriftProximity proximity, out TrackLimitTelemetry? trackLimits,
        out AcReplayFieldSnapshot? replayField)
        => TryParse(json, out proximity, out trackLimits, out replayField, out _);

    /// <summary>The field while driving ("lf") is one more optional part: absent in most messages, and in every old one.</summary>
    public static bool TryParse(string json, out DriftProximity proximity, out TrackLimitTelemetry? trackLimits,
        out AcReplayFieldSnapshot? replayField, out AcLiveFieldSnapshot? liveField)
    {
        proximity = DriftProximity.None;
        trackLimits = null;
        replayField = null;
        liveField = null;
        if (json.Length > 65536) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("m", out var magic) || magic.ValueKind != JsonValueKind.String
                || magic.GetString() != "PCA1") return false;

            float F(string name) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
                    && v.TryGetSingle(out var d) && float.IsFinite(d) ? d : 0f;

            // -1 betekent "niets gemeten"; nul zou "raakt de muur" betekenen. Een veld dat
            // helemaal ontbreekt is ook onbekend - niet nul, want dat leest als contact.
            float Known(string name)
            {
                if (!root.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number
                    || !v.TryGetSingle(out var d)) return float.NaN;
                return float.IsFinite(d) && d >= 0 ? d : float.NaN;
            }

            proximity = new DriftProximity(
                Known("wl"), Known("wr"), Known("wn"), F("wb"),
                (int)F("oc"), Known("og"), F("ob"), F("oh"),
                F("ocl"), F("os"), F("osl"));
            AcTrackLimitMessage.TryParse(root, out trackLimits);
            AcReplayFieldMessage.TryParse(root, out replayField);
            AcLiveFieldMessage.TryParse(root, out liveField);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
