using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// Luistert op een UDP-poort van deze computer en onthoudt alleen het laatste pakket: de app leest
/// 20 keer per seconde, de game stuurt vaker, en alleen de nieuwste stand telt. Voor de games die hun
/// telemetrie zo versturen: BeamNG (via de PitCrew-koppeling), DiRT Rally 2.0 en Richard Burns Rally.
/// </summary>
public sealed class UdpLatestReceiver : IDisposable
{
    private readonly object _gate = new();
    private readonly int _minSize;
    private readonly string _name;
    private UdpClient? _udp;
    private Thread? _thread;
    private volatile bool _receiving;
    private byte[]? _latest;
    private long _latestAt;

    public UdpLatestReceiver(int port, int minSize, string name)
    {
        Port = port;
        _minSize = minSize;
        _name = name;
    }

    public int Port { get; }

    /// <summary>Waarom de poort niet open kon (bezet door een ander programma), anders null.</summary>
    public string? LastError { get; private set; }

    /// <summary>Pakketten die te klein waren (bijvoorbeeld een ander formaat in de game ingesteld).</summary>
    public long ShortPackets { get; private set; }

    public long PacketsReceived { get; private set; }

    public bool IsOpen => _udp != null;

    public bool EnsureOpen()
    {
        if (_udp != null) return true;
        try
        {
            var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, Port));
            _udp = udp;
            _receiving = true;
            _thread = new Thread(() => ReceiveLoop(udp)) { IsBackground = true, Name = _name + " UDP" };
            _thread.Start();
            LastError = null;
            return true;
        }
        catch (SocketException ex)
        {
            LastError = $"Poort {Port} is niet beschikbaar ({ex.SocketErrorCode})";
            Debug.WriteLine($"[{_name}] {LastError}");
            return false;
        }
    }

    /// <summary>Het laatste pakket en hoe oud het is (ms); null als er nog niets kwam.</summary>
    public (byte[]? Data, long AgeMs) Latest
    {
        get
        {
            lock (_gate)
                return (_latest, _latest == null ? long.MaxValue : Environment.TickCount64 - _latestAt);
        }
    }

    private void ReceiveLoop(UdpClient udp)
    {
        var from = new IPEndPoint(IPAddress.Any, 0);
        while (_receiving)
        {
            try
            {
                var bytes = udp.Receive(ref from);
                if (!IPAddress.IsLoopback(from.Address)) continue;
                lock (_gate)
                {
                    if (bytes.Length < _minSize)
                    {
                        ShortPackets++;
                        continue;
                    }
                    _latest = bytes;
                    _latestAt = Environment.TickCount64;
                    PacketsReceived++;
                }
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                // Windows meldt een eerder ICMP-bericht bij de volgende Receive; negeren.
            }
            catch (SocketException)
            {
                if (!_receiving) break;
            }
        }
    }

    public void Close()
    {
        _receiving = false;
        var udp = _udp;
        _udp = null;
        udp?.Dispose();
        _thread = null;
        lock (_gate)
        {
            _latest = null;
            PacketsReceived = 0;
        }
    }

    public void Dispose() => Close();
}
