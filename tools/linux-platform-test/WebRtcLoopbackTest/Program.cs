using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Concentus.Structs;
using PitCrewSharp.Services;
using SIPSorcery.Net;

if (!OperatingSystem.IsLinux()) { Console.Error.WriteLine("This suite requires real Linux UDP sockets and SIPSorcery DTLS/SRTP."); return 2; }
string evidence = args.Length > 0 ? Path.GetFullPath(args[0]) : "/artifacts/webrtc";
Directory.CreateDirectory(evidence);
var checks = new List<object>(); int passed = 0, failed = 0;
void Check(string name, bool okay, string? detail = null)
{
    Console.WriteLine($"{(okay ? "PASS" : "FAIL")} {name}" + (detail == null ? "" : ": " + detail));
    checks.Add(new { name, passed = okay, detail }); if (okay) passed++; else failed++;
}
var events = new ConcurrentQueue<string>();
try
{
    using var a = new WebRtcPeerService(2, "loopback-b", System.Net.IPAddress.Loopback);
    using var b = new WebRtcPeerService(1, "loopback-a", System.Net.IPAddress.Loopback);
    var toA = new ConcurrentQueue<RTCIceCandidateInit>(); var toB = new ConcurrentQueue<RTCIceCandidateInit>();
    var candidates = new ConcurrentQueue<string>();
    int portA = 0;
    a.OnIceCandidateGathered += (_, candidate) =>
    {
        candidates.Enqueue(candidate.candidate); toB.Enqueue(candidate);
        var parts = candidate.candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 5 && int.TryParse(parts[5], out int port)) Volatile.Write(ref portA, port);
    };
    b.OnIceCandidateGathered += (_, candidate) => { candidates.Enqueue(candidate.candidate); toA.Enqueue(candidate); };
    a.OnConnectionStateChanged += (_, state) => events.Enqueue("a " + state);
    b.OnConnectionStateChanged += (_, state) => events.Enqueue("b " + state);
    using var stopPump = new CancellationTokenSource();
    bool ready = false;
    var pump = Task.Run(async () =>
    {
        while (!stopPump.IsCancellationRequested)
        {
            if (Volatile.Read(ref ready))
            {
                while (toA.TryDequeue(out var candidate)) a.AddIceCandidate(candidate);
                while (toB.TryDequeue(out var candidate)) b.AddIceCandidate(candidate);
            }
            await Task.Delay(5, stopPump.Token);
        }
    });
    var receivedA = new DecodedAudio(); var receivedB = new DecodedAudio();
    a.OnAudioReceived += (_, packet) => receivedA.Receive(packet);
    b.OnAudioReceived += (_, packet) => receivedB.Receive(packet);
    var offer = await a.CreateOfferAsync(new List<RTCIceServer>());
    Check("real service creates an audio-only Opus SDP offer without ICE servers", offer != null && offer.sdp.Contains("opus/48000/2", StringComparison.OrdinalIgnoreCase) && !offer.sdp.Contains("m=video", StringComparison.OrdinalIgnoreCase));
    if (offer == null) throw new IOException("No offer was generated.");
    var answer = await b.CreateAnswerAsync(offer, new List<RTCIceServer>());
    Check("the second real service creates its SDP answer", answer != null);
    if (answer == null) throw new IOException("No answer was generated.");
    await a.SetRemoteAnswerAsync(answer); Volatile.Write(ref ready, true);
    var clock = Stopwatch.StartNew();
    while (clock.Elapsed < TimeSpan.FromSeconds(12) && (a.ConnectionState != RTCPeerConnectionState.connected || b.ConnectionState != RTCPeerConnectionState.connected)) await Task.Delay(20);
    Check("two Linux peers complete host ICE and DTLS/SRTP negotiation", a.ConnectionState == RTCPeerConnectionState.connected && b.ConnectionState == RTCPeerConnectionState.connected,
        string.Join(",", events));
    Check("all exchanged candidates are host candidates with no STUN/TURN relay", candidates.Count > 0 && candidates.All(c => c.Contains("typ host", StringComparison.OrdinalIgnoreCase)), string.Join(" | ", candidates));
    for (int frame = 0; frame < 60; frame++)
    {
        a.SendAudio(Pcm(440, frame)); b.SendAudio(Pcm(660, frame)); await Task.Delay(20);
    }
    Check("A encodes PCM into real Opus packets delivered to B over SRTP", receivedB.Packets >= 20 && receivedB.Errors == 0 && receivedB.ShortPackets > 0, receivedB.Description(440));
    Check("B encodes PCM into real Opus packets delivered to A over SRTP", receivedA.Packets >= 20 && receivedA.Errors == 0 && receivedA.ShortPackets > 0, receivedA.Description(660));
    Check("decoded remote audio preserves A's actual 440Hz tone", receivedB.Peak > .1 && receivedB.Coherence(440) > .2, receivedB.Description(440));
    Check("decoded remote audio preserves B's actual 660Hz tone", receivedA.Peak > .1 && receivedA.Coherence(660) > .2, receivedA.Description(660));
    Check("the actual RTP UDP socket owns its advertised loopback port before disposal", portA > 0 && !CanBind(portA));
    a.Dispose(); int countA = receivedA.Packets;
    Check("peer disposal releases the actual kernel UDP socket rather than only filtering events", portA > 0 && CanBind(portA));
    for (int frame = 60; frame < 90; frame++) { b.SendAudio(Pcm(660, frame)); await Task.Delay(20); }
    Check("disposing a receiving peer closes its transport and prevents later audio", a.ConnectionState == RTCPeerConnectionState.closed && receivedA.Packets == countA);
    b.Dispose(); int countB = receivedB.Packets;
    a.SendAudio(Pcm(440, 91)); b.SendAudio(Pcm(660, 91)); a.Dispose(); b.Dispose(); await Task.Delay(150);
    Check("disposed peers accept repeated disposal and cannot transmit further audio", receivedA.Packets == countA && receivedB.Packets == countB);
    var afterDispose = await a.CreateOfferAsync(new List<RTCIceServer>());
    Check("an offer cannot resurrect the transport of a disposed peer", afterDispose == null && a.ConnectionState == RTCPeerConnectionState.closed);
    stopPump.Cancel(); try { await pump; } catch (OperationCanceledException) { }
}
catch (Exception error) { Check("real WebRTC loopback exception", false, error.ToString()); }
File.WriteAllLines(Path.Combine(evidence, "connection-events.log"), events);
File.WriteAllText(Path.Combine(evidence, "result.json"), JsonSerializer.Serialize(new { passed, failed, checks }, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"{passed} passed, {failed} failed; evidence {evidence}");
return failed == 0 ? 0 : 1;

static byte[] Pcm(int frequency, int frame)
{
    var bytes = new byte[1920];
    for (int sample = 0; sample < 960; sample++)
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(sample * 2), (short)(Math.Sin(2 * Math.PI * frequency * (frame * 960 + sample) / 48000) * 12000));
    return bytes;
}

static bool CanBind(int port)
{
    using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    try { socket.Bind(new IPEndPoint(IPAddress.Loopback, port)); return true; }
    catch (SocketException error) when (error.SocketErrorCode == SocketError.AddressAlreadyInUse) { return false; }
}

sealed class DecodedAudio
{
    private readonly object _gate = new();
#pragma warning disable CS0618
    private readonly OpusDecoder _decoder = new(48000, 1);
#pragma warning restore CS0618
    private readonly List<short> _samples = new();
    private int _packets, _errors, _shortPackets;
    public int Packets => Volatile.Read(ref _packets);
    public int Errors => Volatile.Read(ref _errors);
    public int ShortPackets => Volatile.Read(ref _shortPackets);
    public void Receive(byte[] packet)
    {
        Interlocked.Increment(ref _packets);
        if (packet.Length < 1920) Interlocked.Increment(ref _shortPackets);
        lock (_gate)
        {
            try
            {
                var pcm = new short[5760];
#pragma warning disable CS0618
                int length = _decoder.Decode(packet, 0, packet.Length, pcm, 0, pcm.Length, false);
#pragma warning restore CS0618
                _samples.AddRange(pcm.AsSpan(0, length).ToArray());
            }
            catch { Interlocked.Increment(ref _errors); }
        }
    }
    public double Peak { get { lock (_gate) return _samples.Select(s => Math.Abs(s / 32768.0)).DefaultIfEmpty().Max(); } }
    public double Coherence(int frequency)
    {
        lock (_gate)
        {
            int start = Math.Min(4800, _samples.Count), count = _samples.Count - start;
            double sine = 0, cosine = 0, power = 0;
            for (int i = 0; i < count; i++)
            {
                double sample = _samples[start + i] / 32768.0, phase = 2 * Math.PI * frequency * i / 48000;
                sine += sample * Math.Sin(phase); cosine += sample * Math.Cos(phase); power += sample * sample;
            }
            return power == 0 || count == 0 ? 0 : (sine * sine + cosine * cosine) / count / power;
        }
    }
    public string Description(int frequency) => $"packets={Packets}, decodeErrors={Errors}, peak={Peak:F3}, coherence={Coherence(frequency):F3}";
}
