using System.IO.MemoryMappedFiles;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory.RaceRoom;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>Read-only native RaceRoom API 3.6 ($R3E; 3.5 still read), including the explicit replay flag and the complete scoring field.</summary>
public sealed class RaceRoomSharedMemoryReader : ITelemetryReader
{
    public string GameName => "RaceRoom Racing Experience";
    public static readonly string[] ProcessNames = ["RRRE", "RRRE64"];
    private readonly object _sync = new();
    private readonly string _mapName;
    private readonly Func<bool> _isGameRunning;
    private MemoryMappedFile? _map;
    private MemoryMappedViewAccessor? _view;
    private readonly byte[] _buffer = new byte[RaceRoomFrameParser.Size];
    private readonly byte[] _verify = new byte[RaceRoomFrameParser.Size];
    private RaceRoomNames? _names;
    public bool IsConnected { get; private set; }
    public string? LastConnectError { get; private set; }
    /// <summary>Where the car names came from (or why not), once they are loaded; for the log.</summary>
    public string? NamesNote { get; private set; }
    public event EventHandler<bool>? ConnectionChanged;
    public static bool IsGameProcessRunning() => ProcessCheck.AnyRunning(ProcessNames);

    public RaceRoomSharedMemoryReader() : this("$R3E", IsGameProcessRunning) { }
    // A private map and process probe let the offline integration check exercise the actual reader without touching a game.
    internal RaceRoomSharedMemoryReader(string mapName, Func<bool> isGameRunning)
    { _mapName = mapName; _isGameRunning = isGameRunning; }

    public bool TryConnect()
    {
        lock (_sync)
        {
            if (IsConnected) return true;
            try
            {
                _map = SharedMemoryMap.OpenRead(_mapName);
                _view = _map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                if (_view.Capacity < _buffer.Length)
                { LastConnectError = "RaceRoom map is smaller than the verified API layout."; Close(); return false; }
                // Once per reader, at the first connection (about 50 ms for the 2.3 MB file)
                _names ??= RaceRoomNames.Load(note => NamesNote = note);
                IsConnected = true;
                LastConnectError = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { LastConnectError = ex.Message; Close(); return false; }
        }
        ConnectionChanged?.Invoke(this, true);
        return true;
    }

    public TelemetryData? ReadTelemetry()
    {
        if (IsConnected && !_isGameRunning()) { Disconnect(); return null; }
        if (!IsConnected && (!_isGameRunning() || !TryConnect())) return null;
        lock (_sync)
        {
            if (_view == null || _map == null) return null;
            try
            {
                // The native API has no publication sequence. Accept only two identical bounded copies; a concurrently
                // updated field is dropped instead of splicing replay state, driver identity and car physics together.
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    SharedMemoryMap.Refresh(_map);
                    _view.ReadArray(0, _buffer, 0, _buffer.Length);
                    _view.ReadArray(0, _verify, 0, _verify.Length);
                    if (_buffer.AsSpan().SequenceEqual(_verify))
                    {
                        var frame = RaceRoomFrameParser.Parse(_buffer, _names);
                        LastConnectError = null;
                        return frame;
                    }
                }
                LastConnectError = "no two identical RaceRoom snapshots in three reads";
                return null;
            }
            catch (InvalidDataException ex) { LastConnectError = ex.Message; return null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            { LastConnectError = ex.Message; }
        }
        Disconnect();
        return null;
    }

    public void Disconnect()
    {
        bool connected;
        lock (_sync) { connected = IsConnected; Close(); }
        if (connected) ConnectionChanged?.Invoke(this, false);
    }
    private void Close() { _view?.Dispose(); _map?.Dispose(); _view = null; _map = null; IsConnected = false; }
    public void Dispose() => Disconnect();
}
